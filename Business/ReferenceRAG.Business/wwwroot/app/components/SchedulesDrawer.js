import { defineComponent, ref, watch } from 'vue';
import { useMessage } from 'naive-ui';
import { ragFetch as fetch } from '/core/transport/index.js';
import { API_URL } from '/app/config/env.js';

const SchedulesDrawer = defineComponent({
    name: 'SchedulesDrawer',
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] }
    },
    emits: ['update:show'],
    setup(props) {
        const message = useMessage();
        const loading = ref(false);
        const schedules = ref([]);

        const name = ref('');
        const targetType = ref('kb_sync');
        const triggerType = ref('cron');
        const cronExpr = ref('0 3 * * *');
        const intervalMinutes = ref(60);
        const concurrencyPolicy = ref('forbid');
        const kbId = ref('');
        const filterQuery = ref('');
        const goal = ref('定时增量整理与脉络汇总');

        const loadSchedules = async () => {
            loading.value = true;
            try {
                const res = await fetch(`${API_URL}/schedules`);
                if (res.ok) schedules.value = await res.json();
            } catch (e) {
                message.error(`加载定时任务失败: ${e.message}`);
            } finally {
                loading.value = false;
            }
        };

        watch(() => props.show, (v) => { if (v) loadSchedules(); });

        const createSchedule = async () => {
            const payload = targetType.value === 'kb_sync'
                ? { knowledgeBaseId: kbId.value }
                : { knowledgeBaseId: kbId.value, filterQuery: filterQuery.value || null, goal: goal.value, maxUnits: 10, useLlm: true };

            try {
                const res = await fetch(`${API_URL}/schedules`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({
                        name: name.value.trim() || `${targetType.value}-${Date.now().toString().slice(-4)}`,
                        enabled: true,
                        triggerType: triggerType.value,
                        cronExpr: triggerType.value === 'cron' ? cronExpr.value.trim() : null,
                        intervalSeconds: (intervalMinutes.value || 60) * 60,
                        concurrencyPolicy: concurrencyPolicy.value,
                        targetType: targetType.value,
                        targetPayloadJson: JSON.stringify(payload),
                        maxTotalTokens: 50000
                    })
                });
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                message.success('定时任务已创建');
                name.value = '';
                await loadSchedules();
            } catch (e) {
                message.error(`创建失败: ${e.message}`);
            }
        };

        const actionSchedule = async (id, action) => {
            try {
                const method = action === 'delete' ? 'DELETE' : 'POST';
                const url = action === 'delete' ? `${API_URL}/schedules/${id}` : `${API_URL}/schedules/${id}/${action}`;
                const res = await fetch(url, { method });
                if (!res.ok) throw new Error(`HTTP ${res.status}`);
                message.success(`操作 ${action} 成功`);
                await loadSchedules();
            } catch (e) {
                message.error(`操作失败: ${e.message}`);
            }
        };

        const fmtTime = (ms) => ms ? new Date(ms).toLocaleString() : '—';

        return {
            loading, schedules, name, targetType, triggerType, cronExpr, intervalMinutes,
            concurrencyPolicy, kbId, filterQuery, goal,
            loadSchedules, createSchedule, actionSchedule, fmtTime
        };
    },
    template: `
      <n-drawer :show="show" @update:show="$emit('update:show', $event)" width="min(580px, 100vw)" placement="right">
        <n-drawer-content title="定时任务与增量整理调度" closable>
          <n-space vertical :size="12">
            <n-card size="small" title="新建定时任务">
              <n-space vertical :size="8">
                <n-input v-model:value="name" placeholder="任务名称（如：每日凌晨知识库增量同步）" size="small" />
                <n-space :size="8">
                  <n-select v-model:value="targetType" size="small" style="width: 170px" :options="[
                    { label: '知识库增量同步', value: 'kb_sync' },
                    { label: '范围限定 AI 汇总', value: 'ai_scoped_analysis' }
                  ]" />
                  <n-select v-model:value="triggerType" size="small" style="width: 120px" :options="[
                    { label: 'Cron 表达式', value: 'cron' },
                    { label: '固定间隔', value: 'interval' }
                  ]" />
                  <n-select v-model:value="concurrencyPolicy" size="small" style="width: 130px" :options="[
                    { label: '禁止重入(Forbid)', value: 'forbid' },
                    { label: '替换旧任务(Replace)', value: 'replace' },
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
                <n-button size="small" type="primary" @click="createSchedule">创建并启用</n-button>
              </n-space>
            </n-card>

            <n-card size="small" title="已注册定时任务">
              <template #header-extra>
                <n-button size="tiny" secondary :loading="loading" @click="loadSchedules">刷新</n-button>
              </template>
              <n-space vertical :size="8">
                <div v-if="schedules.length === 0" style="opacity: 0.6; font-size: 12px">暂无定时任务</div>
                <div v-for="s in schedules" :key="s.ScheduleId || s.scheduleId" style="padding: 8px; border-radius: 6px; background: rgba(128,128,128,0.08); font-size: 12px">
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                    <strong>{{ s.Name || s.name }}</strong>
                    <n-tag size="tiny" :type="(s.State || s.state) === 'Scheduled' ? 'success' : 'warning'">{{ s.State || s.state }}</n-tag>
                  </div>
                  <div style="opacity: 0.8; margin-bottom: 6px">
                    目标: {{ s.TargetType || s.targetType }} · 触发: {{ (s.CronExpr || s.cronExpr) || ((s.IntervalSeconds || s.intervalSeconds) + 's') }} · 下次: {{ fmtTime(s.NextRunUtcMs || s.nextRunUtcMs) }}
                  </div>
                  <n-space :size="6">
                    <n-button size="tiny" type="primary" secondary @click="actionSchedule(s.ScheduleId || s.scheduleId, 'trigger-now')">立即执行</n-button>
                    <n-button v-if="(s.State || s.state) !== 'Paused'" size="tiny" secondary @click="actionSchedule(s.ScheduleId || s.scheduleId, 'pause')">暂停</n-button>
                    <n-button v-else size="tiny" type="success" secondary @click="actionSchedule(s.ScheduleId || s.scheduleId, 'resume')">恢复</n-button>
                    <n-button size="tiny" type="error" ghost @click="actionSchedule(s.ScheduleId || s.scheduleId, 'delete')">删除</n-button>
                  </n-space>
                </div>
              </n-space>
            </n-card>
          </n-space>
        </n-drawer-content>
      </n-drawer>
    `
});

export default SchedulesDrawer;
