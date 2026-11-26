import { computed, defineComponent, ref, shallowRef } from 'vue';

const pathCategories = {
    indexOnly: '仅索引 · 待清理',
    diskOnly: '仅磁盘 · 待入库',
    modified: '待更新或重新解析',
    parseFailures: '既有解析失败',
    excludedByRule: '规则排除',
    ambiguous: '路径有歧义 · 保留索引'
};

const getErrorMessage = (error) =>
    error.response?.data?.message || error.response?.data?.Message || error.message || '请求失败';

const component = defineComponent({
    name: 'FolderReconciliationModal',
    props: {
        target: { type: Object, required: true },
        loadPreview: { type: Function, required: true },
        submitPlan: { type: Function, required: true }
    },
    emits: ['close', 'submitted'],
    setup(props, { emit }) {
        const { kbId, connectorId } = props.target;
        const preview = shallowRef(null);
        const loading = ref(false);
        const applying = ref(false);
        const includeExcluded = ref(false);
        const confirmed = ref(false);
        const error = ref('');
        const visibleCounts = ref({});
        const pathGroups = computed(() => preview.value
            ? Object.entries(pathCategories).map(([key, label]) => {
                const paths = preview.value[key];
                const excludedAction = preview.value.includeExcluded ? ' · 待清理' : ' · 保留索引';
                return { key, label: key === 'excludedByRule' ? label + excludedAction : label, paths, visibleCount: visibleCounts.value[key] ?? 10 };
            })
            : []);
        const requiresConfirmation = computed(() => Boolean(preview.value?.requiresConfirmation || preview.value?.includeExcluded));
        const cleanupCount = computed(() => {
            const plan = preview.value;
            return plan ? plan.indexOnly.length + (plan.includeExcluded ? plan.excludedByRule.length : 0) : 0;
        });
        const canApply = computed(() => {
            const plan = preview.value;
            return !loading.value && !applying.value && plan?.isComplete === true && Boolean(plan.planToken)
                && plan.includeExcluded === includeExcluded.value && (!requiresConfirmation.value || confirmed.value);
        });

        const reloadPreview = async () => {
            if (loading.value || applying.value) return;
            loading.value = true;
            if (preview.value) preview.value = { ...preview.value, planToken: null };
            confirmed.value = false;
            error.value = '';
            visibleCounts.value = {};
            try {
                const response = await props.loadPreview(kbId, connectorId, includeExcluded.value);
                if (response.data.includeExcluded !== includeExcluded.value) throw new Error('预览范围与当前选择不一致。');
                preview.value = response.data;
            } catch (err) {
                preview.value = null;
                error.value = '预览失败。' + getErrorMessage(err);
            } finally {
                loading.value = false;
            }
        };

        const changeIncludeExcluded = async (checked) => {
            if (loading.value || applying.value || checked === includeExcluded.value) return;
            includeExcluded.value = checked;
            await reloadPreview();
        };

        const applyPlan = async () => {
            if (!canApply.value) return;
            const plan = preview.value;
            applying.value = true;
            try {
                const response = await props.submitPlan(kbId, connectorId, plan.planToken, confirmed.value, plan.includeExcluded);
                emit('submitted', response.data.id);
            } catch (err) {
                error.value = '提交失败。' + getErrorMessage(err) + ' 请重新预览后提交。';
                preview.value = { ...plan, planToken: null };
                confirmed.value = false;
            } finally {
                applying.value = false;
            }
        };

        const close = () => {
            if (!applying.value) emit('close');
        };
        const showMore = (group) => {
            visibleCounts.value[group.key] = group.visibleCount + 100;
        };
        void reloadPreview();

        const __returned__ = {
            preview, loading, applying, confirmed, error, pathGroups, canApply,
            includeExcluded, changeIncludeExcluded, requiresConfirmation, cleanupCount,
            reloadPreview, applyPlan, close, showMore
        };
        return __returned__;
    }
});

component.template = `
    <n-modal :show="true" preset="card" title="文件夹索引对账预览"
      style="width: 640px; max-width: 95vw;" :mask-closable="false"
      :closable="!applying" :close-on-esc="!applying" @update:show="close">
      <n-space vertical :size="12" style="max-height: 62vh; overflow-y: auto;">
        <n-text depth="2" style="overflow-wrap: anywhere;"><bdi>{{ target.targetPath }}</bdi></n-text>
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-checkbox v-if="includeExcluded || preview?.excludedByRule.length" :checked="includeExcluded"
          :disabled="loading || applying" @update:checked="changeIncludeExcluded">
          同时清理已被规则排除的索引
        </n-checkbox>
        <n-spin v-if="loading" size="small" description="正在比对磁盘目录与知识库索引…" />
        <template v-else-if="preview">
          <n-alert v-if="!preview.isComplete" type="warning" title="目录扫描不完整，无法提交对账">
            <div v-for="(detail, index) in preview.errors" :key="index" style="overflow-wrap: anywhere;">{{ detail }}</div>
          </n-alert>
          <n-space :size="8">
            <n-tag size="small" :type="preview.isComplete ? 'success' : 'warning'">{{ preview.isComplete ? '扫描完整' : '部分扫描结果' }}</n-tag>
            <n-tag size="small">索引 {{ preview.indexCount }}</n-tag>
            <n-tag size="small">磁盘 {{ preview.diskCount }}</n-tag>
            <n-tag size="small">匹配 {{ preview.matchedCount }}</n-tag>
          </n-space>
          <details v-for="group in pathGroups" :key="group.key"
            :open="group.paths.length > 0 && (group.key === 'indexOnly' || (group.key === 'excludedByRule' && preview.includeExcluded))">
            <summary>{{ group.label }}（{{ group.paths.length }}）</summary>
            <ul v-if="group.paths.length" style="margin: 4px 0; padding-inline-start: 24px; overflow-wrap: anywhere; white-space: pre-wrap;">
              <li v-for="(path, index) in group.paths.slice(0, group.visibleCount)" :key="index"><bdi>{{ path }}</bdi></li>
            </ul>
            <n-button v-if="group.paths.length > group.visibleCount" size="tiny" text @click="showMore(group)">
              继续显示（还有 {{ group.paths.length - group.visibleCount }} 条）
            </n-button>
          </details>
          <n-text depth="2">规则排除项的索引默认保留。作业先同步新增和更新，再复核并清理本次选定的知识库索引记录。磁盘文件会保留。</n-text>
          <n-checkbox v-if="preview.planToken && requiresConfirmation" v-model:checked="confirmed" :disabled="applying">
            我已核对目录及 {{ cleanupCount }} 条待清理的索引记录
          </n-checkbox>
        </template>
      </n-space>
      <template #footer>
        <n-space justify="end">
          <n-button :disabled="applying" @click="close">取消</n-button>
          <n-button :disabled="applying || loading" @click="reloadPreview">重新预览</n-button>
          <n-button :type="cleanupCount ? 'error' : 'primary'" :disabled="!canApply" :loading="applying" @click="applyPlan">
            {{ cleanupCount ? '同步并清理 ' + cleanupCount + ' 条索引' : '提交对账同步' }}
          </n-button>
        </n-space>
      </template>
    </n-modal>
`;

export default component;
