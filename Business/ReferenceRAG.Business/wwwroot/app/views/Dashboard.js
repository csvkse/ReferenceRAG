import { useCenter } from '../services/center.js';
import { useAuthStore } from '../stores/auth.js';
import { visiblePages } from '../navigation/registry.js';
import { defineComponent as _defineComponent } from 'vue';
import { ref, computed, onMounted, onUnmounted, onActivated, h } from 'vue';
import { useRouter } from 'vue-router';
import { NTag, NButton, NSpace, NCard, NGrid, NGi, NStatistic, NIcon, NProgress, NList, NListItem, NThing, NText, NDataTable, NDescriptions, NDescriptionsItem, useMessage } from 'naive-ui';
import { LayersOutline, FolderOutline, DocumentTextOutline, GridOutline, SearchOutline, AddOutline, ChatbubblesOutline } from '@vicons/ionicons5';
import { knowledgeBasesApi, indexApi } from '/app/api/index.js';
import { loadKbSpecMap, kbModelLabel } from '/shared/kb-label.js';
import { useIndexStore } from '/app/stores/index.js';
import { JobCenter } from '/core/jobs/JobCenter.js';
import { useBreakpoints } from '/core/responsive.js';

const component = /*@__PURE__*/ _defineComponent({
    ...{ name: 'Dashboard' },
    __name: 'Dashboard',
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const auth = useAuthStore();
        const summary = ref(null);
        const center = useCenter(() => auth.profile?.read && center.read('summary', '/workflows/summary', data => {
            summary.value = typeof data.running === 'number' ? data : null;
        }), () => { summary.value = null; });
        const shortcuts = computed(() => visiblePages(auth.authorized, auth.profile).filter(page => page.quick));
        const message = useMessage();
        const indexStore = useIndexStore();
        const { isMobile } = useBreakpoints();

        const stats = ref(null);
        const knowledgeBases = ref([]);
        const connectorsMap = ref({});
        const loadingKbs = ref(false);
        const kbSpecMap = ref({});

        const totalConnectors = computed(() => {
            return Object.values(connectorsMap.value).reduce((sum, list) => sum + (list?.length || 0), 0);
        });

        // 知识库列表总文件数：按连接器的物理统计求和（与源管理计数同源），
        // 不再用 /index/summary 的旧单库快照（纯 KB 架构下它会偏小/过期）。
        const totalKbFiles = computed(() => {
            return Object.values(connectorsMap.value)
                .flat()
                .reduce((sum, c) => sum + (c?.documentCount || 0), 0);
        });

        const kbColumns = [
            {
                title: '知识库名称',
                key: 'name',
                render: (row) => h('span', { style: 'font-weight: 600;' }, row.name)
            },
            {
                title: '嵌入模型规范',
                key: 'embeddingSpecId',
                render: (row) => h(NTag, { type: 'info', size: 'small', secondary: true }, {
                    default: () => kbModelLabel(row, kbSpecMap.value)
                })
            },
            {
                title: '挂载连接器',
                key: 'connectorCount',
                width: 120,
                render: (row) => {
                    const count = connectorsMap.value[row.id]?.length ?? 0;
                    return h(NTag, { size: 'small', round: true }, {
                        default: () => `📁 ${count} 个目录`
                    });
                }
            },
            {
                title: '状态',
                key: 'enabled',
                width: 90,
                render: (row) => h(NTag, { type: row.enabled !== false ? 'success' : 'default', size: 'small' }, {
                    default: () => row.enabled !== false ? '就绪' : '停用'
                })
            },
            {
                title: '操作',
                key: 'actions',
                width: 180,
                render: (row) => h(NSpace, { size: 'small' }, {
                    default: () => [
                        h(NButton, {
                            size: 'small',
                            type: 'primary',
                            secondary: true,
                            onClick: () => router.push('/search')
                        }, {
                            default: () => '去检索'
                        }),
                        h(NButton, {
                            size: 'small',
                            onClick: () => router.push('/knowledge-bases')
                        }, {
                            default: () => '管理'
                        })
                    ]
                })
            }
        ];

        const loadStats = async () => {
            try {
                const response = await indexApi.getSummary();
                stats.value = response.data;
            }
            catch (error) {
                console.warn('加载检索性能数据失败:', error);
            }
        };

        const loadKnowledgeBases = async (silent = false) => {
            if (!silent) loadingKbs.value = true;
            try {
                const [response, specs] = await Promise.all([
                    knowledgeBasesApi.getAll(),
                    loadKbSpecMap()
                ]);
                kbSpecMap.value = specs;
                knowledgeBases.value = response.data || [];

                const map = {};
                await Promise.all(knowledgeBases.value.map(async (kb) => {
                    try {
                        const connRes = await knowledgeBasesApi.getConnectors(kb.id);
                        map[kb.id] = connRes.data || [];
                    } catch (e) {
                        map[kb.id] = [];
                    }
                }));
                connectorsMap.value = map;
            }
            catch (error) {
                console.error('加载知识库列表失败:', error);
            }
            finally {
                if (!silent) loadingKbs.value = false;
            }
        };

        let unbindDashboardStats = null;
        onMounted(async () => {
            await Promise.all([loadStats(), loadKnowledgeBases()]);
            await indexStore.connect();
            try {
                await JobCenter.initialize();
                unbindDashboardStats = JobCenter.registerRefresher('dashboard_stats', async () => {
                    await Promise.all([loadStats(), loadKnowledgeBases(true)]);
                });
            } catch (err) {
                console.warn('JobCenter 初始化失败:', err);
            }
        });

        onUnmounted(() => {
            unbindDashboardStats?.();
        });

        let initialActivation = true;
        onActivated(async () => {
            if (initialActivation) { initialActivation = false; return; }
            await Promise.all([loadStats(), loadKnowledgeBases(true)]);
        });

        const __returned__ = {
            shortcuts, summary,
            isMobile, router, message, indexStore, stats, knowledgeBases, connectorsMap, loadingKbs, kbSpecMap,
            kbModelLabel, totalConnectors, totalKbFiles, kbColumns, loadStats, loadKnowledgeBases,
            get NButton() { return NButton; },
            get NSpace() { return NSpace; },
            get NCard() { return NCard; },
            get NGrid() { return NGrid; },
            get NGi() { return NGi; },
            get NStatistic() { return NStatistic; },
            get NIcon() { return NIcon; },
            get NProgress() { return NProgress; },
            get NList() { return NList; },
            get NListItem() { return NListItem; },
            get NThing() { return NThing; },
            get NText() { return NText; },
            get NDataTable() { return NDataTable; },
            get NDescriptions() { return NDescriptions; },
            get NDescriptionsItem() { return NDescriptionsItem; },
            get LayersOutline() { return LayersOutline; },
            get FolderOutline() { return FolderOutline; },
            get DocumentTextOutline() { return DocumentTextOutline; },
            get GridOutline() { return GridOutline; },
            get SearchOutline() { return SearchOutline; },
            get AddOutline() { return AddOutline; },
            get ChatbubblesOutline() { return ChatbubblesOutline; }
        };
        return __returned__;
    }
});

component.template = `
  <n-space vertical :size="20">
    <!-- Stats Cards (移动端 2×2 紧凑宫格，避免竖排堆叠挤压首屏) -->
    <n-grid cols="2 m:4" responsive="screen" :x-gap="isMobile ? 10 : 20" :y-gap="isMobile ? 10 : 20">
      <n-gi>
        <n-card>
          <n-statistic label="知识库总数" :value="knowledgeBases?.length || 0">
            <template #prefix>
              <n-icon :component="LayersOutline" />
            </template>
          </n-statistic>
        </n-card>
      </n-gi>
      <n-gi>
        <n-card>
          <n-statistic label="已挂载连接器" :value="totalConnectors || 0">
            <template #prefix>
              <n-icon :component="FolderOutline" />
            </template>
          </n-statistic>
        </n-card>
      </n-gi>
      <n-gi>
        <n-card>
          <n-statistic label="总文件索引数" :value="totalKbFiles || 0">
            <template #prefix>
              <n-icon :component="DocumentTextOutline" />
            </template>
          </n-statistic>
        </n-card>
      </n-gi>
      <n-gi>
        <n-card>
          <n-statistic label="平均检索时间" :value="(stats?.avgQueryTime || 0).toFixed(1)">
            <template #prefix>
              <n-icon :component="SearchOutline" />
            </template>
            <template #suffix>ms</template>
          </n-statistic>
        </n-card>
      </n-gi>
    </n-grid>

    <n-card v-if="summary" title="工作流概览" size="small">
      <n-space align="center">
        <n-button text type="primary" @click="router.push({name:'Runs'})">运行中 {{ summary.running }} · 排队 {{ summary.queued }}</n-button>
        <n-tag v-if="summary.attention" type="warning">需关注 {{ summary.attention }}</n-tag>
        <n-text>累计 {{ summary.tokens }} Token</n-text>
      </n-space>
    </n-card>
    <!-- Quick Actions -->
    <n-card title="快速操作">
      <n-space>
        <n-button v-for="page in shortcuts" :key="page.id" secondary @click="router.push({name:page.id})">{{ page.title }}</n-button>
      </n-space>
    </n-card>

    <!-- Index Progress -->
    <n-card v-if="indexStore.progressUpdates.length > 0" title="任务执行进度">
      <n-list>
        <n-list-item v-for="progress in indexStore.progressUpdates" :key="progress.indexId">
          <n-thing :title="'任务 ' + progress.indexId">
            <template #description>
              <n-space vertical>
                <n-progress
                  type="line"
                  :percentage="progress.progressPercent !== undefined ? Math.round(progress.progressPercent) : (progress.totalFiles > 0 ? Math.round((progress.processedFiles / progress.totalFiles) * 100) : 0)"
                  status="default"
                />
                <n-text depth="3">{{ progress.currentFile }}</n-text>
              </n-space>
            </template>
          </n-thing>
        </n-list-item>
      </n-list>
    </n-card>

    <!-- Knowledge Bases Summary Table -->
    <n-card title="知识库概览">
      <template #header-extra>
        <n-button text @click="router.push('/knowledge-bases')">
          查看全部
        </n-button>
      </template>
      <div v-if="isMobile" style="display: flex; flex-direction: column; gap: 8px">
        <div
          v-for="kb in knowledgeBases"
          :key="kb.id"
          @click="router.push('/knowledge-bases')"
          style="border: 1px solid rgba(128,128,128,0.2); border-radius: 6px; padding: 10px; cursor: pointer"
        >
          <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
            <n-text strong style="font-size: 14px">{{ kb.name }}</n-text>
            <n-tag size="tiny" type="info" :bordered="false">{{ (connectorsMap[kb.id] || []).length }} 连接器</n-tag>
          </div>
          <n-text depth="3" style="font-size: 12px">{{ kbModelLabel(kb, kbSpecMap) }}</n-text>
        </div>
      </div>
      <n-data-table
        v-else
        :columns="kbColumns"
        :scroll-x="800"
        :data="knowledgeBases"
        :loading="loadingKbs"
        :bordered="false"
        :row-key="(row) => row.id"
      />
    </n-card>

    <!-- System Status -->
    <n-card title="系统概况">
      <n-descriptions :column="3" label-placement="left">
        <n-descriptions-item label="活跃知识库">
          {{ knowledgeBases?.length || 0 }} 个
        </n-descriptions-item>
        <n-descriptions-item label="挂载数据连接器">
          {{ totalConnectors || 0 }} 个
        </n-descriptions-item>
        <n-descriptions-item label="平均查询延迟">
          {{ (stats?.avgQueryTime || 0).toFixed(2) }} ms
        </n-descriptions-item>
      </n-descriptions>
    </n-card>
  </n-space>
`;

export default component;
