import { defineComponent, computed, h, nextTick, onActivated, onDeactivated, onUnmounted, ref, watch } from 'vue';
import { useRouter } from 'vue-router';
import { NButton } from 'naive-ui';
import { graphApi, knowledgeBasesApi } from '/app/api/index.js';
import { createGraphRenderer } from '/app/services/graph/GraphCanvasEngine.js';
import { useExplorerPage } from '/app/services/graph/useExplorerPage.js';
import { useBreakpoints } from '/core/responsive.js';

const typeLabels = { person: '人物', location: '地名', org: '机构', organization: '机构', term: '术语', concept: '概念', tag: '标签' };
const directionLabels = { in: '指向当前实体', out: '从当前实体发出', self: '自环' };
const labelFor = (type) => typeLabels[type] ?? type;

const component = defineComponent({
    name: 'GraphExplorer',
    props: { kbId: String },
    setup(props, { expose }) {
        const router = useRouter();
        const { isMobile } = useBreakpoints();
        const query = ref('');
        const types = ref([]);
        const documentId = ref(null);
        const pathContains = ref('');
        const bookOptions = ref([]);
        const bookError = ref('');
        const bookLoading = ref(false);
        const selected = ref(null);
        const detailHistory = ref([]);
        const detailOpen = ref(false);
        const pageActive = ref(true);
        const detailTab = ref('appearances');
        const entityTable = ref(null);
        const graphElement = ref(null);
        const graphError = ref('');
        let graph = null;
        let localGraphRequest = null;
        let bookRequest = null;
        let inputTimer;
        let returnFocus;
        const graphLoading = ref(false);
        const graphLimited = ref(false);
        const graphEdgeCount = ref(0);
        const entities = useExplorerPage(graphApi.explorerEntities);
        const appearances = useExplorerPage(graphApi.explorerAppearances);
        const relations = useExplorerPage(graphApi.explorerRelations);
        const typeOptions = Object.entries(typeLabels).map(([value, label]) => ({ value, label }));
        const activeDetail = computed(() => detailTab.value === 'appearances' ? appearances : relations);
        const detailItems = computed(() => activeDetail.value.items.value);
        const detailLoading = computed(() => activeDetail.value.loading.value);
        const detailError = computed(() => activeDetail.value.error.value);
        const detailPrevious = computed(() => activeDetail.value.hasPrevious.value);
        const detailNext = computed(() => activeDetail.value.hasNext.value);

        const search = () => entities.load({
            kbId: props.kbId, q: query.value.trim() || undefined, types: types.value.join(',') || undefined,
            documentId: documentId.value || undefined, pathContains: pathContains.value.trim() || undefined
        });
        const loadBooks = async (text) => {
            bookRequest?.abort();
            const request = new AbortController();
            bookRequest = request;
            bookLoading.value = true;
            bookError.value = '';
            try {
                const { data } = await knowledgeBasesApi.getDocuments(props.kbId, { search: text, pageSize: 25 }, request.signal);
                if (bookRequest !== request) return;
                const options = (data.items || []).map(row => ({
                    label: row.sourceKey?.includes('/') && !/^(\/|[A-Za-z]:)/.test(row.sourceKey)
                        ? `${row.title || row.fileName} · ${row.sourceKey}`
                        : row.title || row.fileName,
                    value: row.id
                }));
                const previous = bookOptions.value.find(item => item.value === documentId.value);
                if (previous && !options.some(item => item.value === previous.value)) options.unshift(previous);
                bookOptions.value = options;
            } catch (error) {
                if (bookRequest === request)
                    bookError.value = error.response?.status === 403 ? '当前账号无权列出文档。' : '加载文档失败，请重试。';
            } finally {
                if (bookRequest === request) {
                    bookRequest = null;
                    bookLoading.value = false;
                }
            }
        };
        const searchBooks = (text) => {
            clearTimeout(inputTimer);
            inputTimer = setTimeout(() => loadBooks(text), 250);
        };
        const clearGraph = () => {
            localGraphRequest?.abort();
            localGraphRequest = null;
            graphLoading.value = false;
            graph?.destroy();
            graph = null;
        };
        const loadDetail = () => {
            if (!selected.value || !detailOpen.value) return;
            if (detailTab.value !== 'graph') {
                clearGraph();
                return activeDetail.value.refresh();
            }
            clearGraph();
            const request = new AbortController();
            localGraphRequest = request;
            const root = selected.value;
            graphLoading.value = true;
            graphError.value = '';
            graphEdgeCount.value = 0;
            graphLimited.value = false;
            return graphApi.explorerRelations({ kbId: props.kbId, nodeId: root.nodeId, limit: 100 }, request.signal)
                .then(async ({ data }) => {
                    await nextTick();
                    if (localGraphRequest !== request || !graphElement.value) return;
                    const nodes = new Map();
                    const addNode = (entity) => {
                        if (!nodes.has(entity.nodeId))
                            nodes.set(entity.nodeId, { id: entity.nodeId, type: entity.type, title: entity.title, degree: 0, weight: 0 });
                    };
                    addNode(root);
                    const edges = data.items.map(row => {
                        addNode(row.neighbor);
                        nodes.get(row.fromId).degree++;
                        nodes.get(row.toId).degree++;
                        return { fromId: row.fromId, toId: row.toId, type: row.type, lineNumber: row.weight ?? 1 };
                    });
                    graphLimited.value = Boolean(data.nextCursor);
                    graphEdgeCount.value = edges.length;
                    graph = createGraphRenderer(graphElement.value, {
                        dark: !document.body.classList.contains('light-theme'),
                        onActivateNode: node => {
                            const entity = nodes.get(node.id);
                            if (entity && node.id !== root.nodeId)
                                openDetails({ nodeId: entity.id, title: entity.title, type: entity.type });
                        }
                    }).renderer;
                    graph.setData([...nodes.values()], edges, { preserveSelectionId: root.nodeId });
                })
                .catch(error => {
                    if (localGraphRequest === request)
                        graphError.value = error.response?.data?.error || '加载局部图失败，请重试。';
                })
                .finally(() => {
                    if (localGraphRequest === request) {
                        graphLoading.value = false;
                        localGraphRequest = null;
                    }
                });
        };
        const openDetails = (row, event, remember = true) => {
            if (!detailOpen.value && event?.currentTarget) returnFocus = event.currentTarget;
            if (remember && detailOpen.value && selected.value?.nodeId !== row.nodeId)
                detailHistory.value.push(selected.value);
            clearGraph();
            selected.value = row;
            detailTab.value = 'appearances';
            detailOpen.value = true;
            appearances.reset();
            relations.reset();
            appearances.load({ kbId: props.kbId, nodeId: row.nodeId });
        };
        const previousEntity = () => {
            const row = detailHistory.value.pop();
            if (row) openDetails(row, null, false);
        };
        expose({ openDetails });
        const changeTab = (tab) => {
            clearGraph();
            detailTab.value = tab;
            if (tab === 'graph') {
                loadDetail();
            } else {
                activeDetail.value.load({ kbId: props.kbId, nodeId: selected.value.nodeId });
            }
        };
        const closeDetail = () => {
            detailOpen.value = false;
            detailHistory.value = [];
            clearGraph();
            appearances.cancel();
            relations.cancel();
            nextTick(() => returnFocus?.focus());
        };
        const openReader = (row) => router.push({
            name: 'Reader',
            query: { kbId: props.kbId, documentId: row.documentId }
        });
        const clearFilters = () => {
            query.value = '';
            types.value = [];
            documentId.value = null;
            pathContains.value = '';
            search();
        };
        const entityColumns = [
            { title: '实体', key: 'title', render: row => h(NButton, { text: true, type: 'primary', onClick: event => openDetails(row, event) }, () => row.title) },
            { title: '类型', key: 'type', width: 100, render: row => labelFor(row.type) }
        ];
        const appearanceColumns = [
            { title: '文档与相对路径', key: 'title', render: row => h('div', [h('strong', row.title), h('div', row.relativePath)]) },
            { title: '来源类型', key: 'sourceLabel', width: 100, render: row => ({ Folder: '文件夹', File: '单文件' })[row.sourceLabel] || '未知' },
            { title: '阅读', key: 'reader', width: 148, render: row => row.readerAvailable
                ? h(NButton, { text: true, type: 'primary', onClick: () => openReader(row) }, () => '在阅读器中打开')
                : '当前来源不可打开' }
        ];
        const relationColumns = [
            { title: '关联实体', key: 'neighbor', render: row => h(NButton, { text: true, type: 'primary', onClick: () => openDetails(row.neighbor) }, () => row.neighbor.title) },
            { title: '类型', key: 'type', width: 82, render: row => labelFor(row.neighbor.type) },
            { title: '关系', key: 'relation', width: 130, render: row => ({ co_occurs: '共现', mentions: '提及', related: '关联' })[row.type] || row.type },
            { title: '方向', key: 'direction', width: 138, render: row => row.type === 'co_occurs' ? '双向共现' : directionLabels[row.direction] },
            { title: '权重', key: 'weight', width: 75 }
        ];
        const entityKey = row => row.nodeId;
        const detailKey = row => row.documentId || JSON.stringify([row.fromId, row.toId, row.type]);
        const entityItems = entities.items;
        watch(entityItems, async () => {
            await nextTick();
            entityTable.value?.scrollTo({ top: 0 });
        });
        const entityError = entities.error;
        const entityLoading = entities.loading;
        const entityPrevious = entities.hasPrevious;
        const entityNext = entities.hasNext;
        const previousEntities = entities.previous;
        const nextEntities = entities.next;
        const refreshEntities = entities.refresh;
        const nextDetail = () => activeDetail.value.next();
        const previousDetail = () => activeDetail.value.previous();
        const stopBooks = () => {
            clearTimeout(inputTimer);
            bookRequest?.abort();
            bookRequest = null;
            bookLoading.value = false;
        };
        watch(() => props.kbId, () => {
            stopBooks();
            closeDetail();
            bookOptions.value = [];
            bookError.value = '';
            documentId.value = null;
            search();
        }, { immediate: true });
        onDeactivated(() => {
            pageActive.value = false;
            stopBooks();
            clearGraph();
        });
        onActivated(() => {
            pageActive.value = true;
            if (detailOpen.value && detailTab.value === 'graph') loadDetail();
        });
        onUnmounted(() => {
            stopBooks();
            clearGraph();
            entities.cancel();
            appearances.cancel();
            relations.cancel();
        });
        const __returned__ = {
            isMobile, query, types, documentId, pathContains, typeOptions, bookOptions, bookError, bookLoading,
            searchBooks, loadBooks, search, clearFilters, entityColumns, entityKey,
            entityTable, entityItems, entityError, entityLoading, entityPrevious, entityNext,
            previousEntities, nextEntities, refreshEntities,
            selected, detailHistory, previousEntity, detailOpen, pageActive, detailTab, closeDetail, changeTab, loadDetail, detailKey,
            appearanceColumns, relationColumns, detailItems, detailError, detailLoading, detailPrevious, detailNext,
            nextDetail, previousDetail,
            graphElement, graphLoading, graphError, graphLimited, graphEdgeCount
        };
        return __returned__;
    }
});

component.template = `
    <n-card title="实体探索" size="small">
      <n-space vertical>
        <n-space wrap align="center">
          <n-input v-model:value="query" clearable placeholder="按实体名称查找" aria-label="实体名称" @keyup.enter="search" />
          <n-select v-model:value="types" multiple clearable :options="typeOptions" placeholder="全部实体类型" aria-label="实体类型"
            style="min-width: 168px; max-width: 74vw" />
          <n-select v-model:value="documentId" filterable remote clearable :options="bookOptions" :loading="bookLoading"
            style="width: min(260px, 74vw)" placeholder="查找文档（可选）" aria-label="选择文档"
            @search="searchBooks" @update:show="open => open && !bookOptions.length && loadBooks('')" />
          <n-input v-model:value="pathContains" clearable placeholder="相对路径包含…" aria-label="相对路径" @keyup.enter="search" />
          <n-button type="primary" :loading="entityLoading" @click="search">查询</n-button>
          <n-button quaternary @click="clearFilters">清除条件</n-button>
        </n-space>
        <n-alert v-if="bookError" type="warning">{{ bookError }}</n-alert>
        <n-alert v-if="entityError" type="error">
          {{ entityError }} <n-button size="tiny" @click="refreshEntities">重试</n-button>
        </n-alert>
         <n-data-table ref="entityTable" :data="entityItems" :columns="entityColumns" :row-key="entityKey"
           :loading="entityLoading" :max-height="isMobile ? 'min(42dvh, 360px)' : 'min(55dvh, 480px)'" size="small">
          <template #empty>没有匹配的实体</template>
        </n-data-table>
        <n-space justify="end" v-if="entityPrevious || entityNext">
          <n-button size="small" :disabled="!entityPrevious || entityLoading" @click="previousEntities">上一页</n-button>
          <n-button size="small" :disabled="!entityNext || entityLoading" @click="nextEntities">下一页</n-button>
        </n-space>
      </n-space>
      <n-drawer :show="pageActive && detailOpen" :placement="isMobile ? 'bottom' : 'right'" :height="isMobile ? '85dvh' : undefined"
        :width="isMobile ? '100%' : 700" @update:show="open => !open && closeDetail()">
        <n-drawer-content :title="selected?.title || '实体详情'" closable>
          <n-button v-if="detailHistory.length" text size="small" style="margin-bottom: 12px" @click="previousEntity">返回上一实体</n-button>
          <n-tabs :value="detailTab" @update:value="changeTab" type="segment">
            <n-tab name="appearances">出现于文档</n-tab>
            <n-tab name="relations">直接关系</n-tab>
            <n-tab name="graph">局部图</n-tab>
          </n-tabs>
          <template v-if="detailTab === 'graph'">
            <n-alert v-if="graphError" type="error">{{ graphError }} <n-button size="tiny" @click="loadDetail">重试</n-button></n-alert>
            <n-spin :show="graphLoading">
              <div ref="graphElement" aria-label="实体及直接关系的局部图" style="height: min(54vh, 480px); position: relative;"></div>
            </n-spin>
            <n-text depth="3">已展示 {{ graphEdgeCount }} 条直接关系</n-text>
            <n-button v-if="graphLimited" size="tiny" text @click="changeTab('relations')">已截断，查看全部关系</n-button>
          </template>
          <template v-else>
            <n-alert v-if="detailError" type="error">{{ detailError }} <n-button size="tiny" @click="loadDetail">重试</n-button></n-alert>
            <n-data-table :columns="detailTab === 'appearances' ? appearanceColumns : relationColumns"
              :row-key="detailKey" :data="detailItems" :loading="detailLoading" :scroll-x="500" size="small">
              <template #empty>{{ detailTab === 'appearances' ? '暂无能唯一核实的文档出处' : '暂无直接关系' }}</template>
            </n-data-table>
            <n-space justify="end" v-if="detailPrevious || detailNext">
              <n-button size="small" :disabled="!detailPrevious || detailLoading" @click="previousDetail">上一页</n-button>
              <n-button size="small" :disabled="!detailNext || detailLoading" @click="nextDetail">下一页</n-button>
            </n-space>
          </template>
        </n-drawer-content>
      </n-drawer>
    </n-card>
`;

export default component;
