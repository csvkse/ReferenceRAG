import { defineComponent as _defineComponent } from 'vue';
import { computed, h, nextTick, onMounted, onUnmounted, ref, watch } from 'vue';
import { useRouter } from 'vue-router';
import { NIcon, NPopconfirm, NTag, NSelect, useMessage } from 'naive-ui';
import { RefreshOutline, LayersOutline, AddOutline, TrashOutline } from '@vicons/ionicons5';
import { graphApi, indexJobsApi, knowledgeBasesApi, nerCurationApi } from '/app/api/index.js';
import { createGraphRenderer, NODE_PALETTE } from '/app/services/graph/GraphCanvasEngine.js';
import { reconcileGraphSelectionAfterReload } from '/app/services/graph/GraphSelectionPolicy.js';
import { loadKbSpecMap, kbOptionLabel } from '/shared/kb-label.js';
import { useIndexStore } from '/app/stores/index.js';

const component = /*@__PURE__*/ _defineComponent({
    __name: 'Graph',
    setup(__props, { expose: __expose }) {
        __expose();
        const nodeTypeMeta = {
            document: { label: '文档', tagType: 'info' },
            tag: { label: '标签', tagType: 'success' },
            heading: { label: '标题', tagType: 'warning' },
            external: { label: '外链', tagType: 'error' },
            person: { label: '人名', tagType: 'success' },
            location: { label: '地名', tagType: 'info' },
            org: { label: '机构', tagType: 'warning' },
            term: { label: '术语', tagType: 'default' }
        };
        const nodeTypeOptions = [
            { label: '文档', value: 'document' },
            { label: '标签', value: 'tag' },
            { label: '标题', value: 'heading' },
            { label: '外链', value: 'external' },
            { label: '人名', value: 'person' },
            { label: '地名', value: 'location' },
            { label: '机构', value: 'org' },
            { label: '术语', value: 'term' }
        ];
        const router = useRouter();
        const message = useMessage();
        const indexStore = useIndexStore();

        // 知识库作用域状态
        const knowledgeBases = ref([]);
        const selectedKbId = ref(null);
        const kbSpecMap = ref({});
        const kbOptions = computed(() => [
            { label: '全部知识库 (聚合统计)', value: '__all__' },
            ...knowledgeBases.value.map((k) => ({
                label: kbOptionLabel(k, kbSpecMap.value, { prefix: '📚 ' }),
                value: k.id
            }))
        ]);

        // 「全部知识库」必须以显式哨兵转发：传 null 会被后端当成「第一个库」，
        // 于是页面显示的是某一个库的数字而不是合计（历史缺陷）。
        const getActiveKbId = () => {
            if (!selectedKbId.value) return undefined;
            return selectedKbId.value;
        };

        const loadKnowledgeBases = async () => {
            try {
                const [res, specs] = await Promise.all([
                    knowledgeBasesApi.getAll(),
                    loadKbSpecMap()
                ]);
                knowledgeBases.value = res.data || [];
                kbSpecMap.value = specs;
                if (!selectedKbId.value && knowledgeBases.value.length > 0) {
                    selectedKbId.value = '__all__';
                }
            } catch (err) {
                console.warn('加载知识库列表失败:', err);
            }
        };

        const searchQuery = ref('');
        const nodeId = ref('');
        const depth = ref(1);
        const searching = ref(false);
        const traversing = ref(false);
        const statsLoading = ref(false);
        const rebuilding = ref(false);
        const rebuildDetail = ref('');
        const selectedNodeTypes = ref(nodeTypeOptions.map((option) => option.value));
        let rebuildPollTimer = null;
        const searchResults = ref([]);
        const traversalResult = ref(null);
        const stats = ref({
            nodeCount: 0,
            docCount: 0,
            tagCount: 0,
            headingCount: 0,
            externalCount: 0,
            edgeCount: 0,
            // 作用域回显：让「全部 = N 个库合计」可见，而不是只看到一个裸数字。
            scope: 'single',
            kbIds: [],
            knowledgeBases: []
        });
        // 当前作用域的可读说明（用于统计卡副标题）。
        const scopeLabel = computed(() => {
            if (stats.value?.scope === 'all') {
                const n = (stats.value?.knowledgeBases || []).length || (stats.value?.kbIds || []).length;
                return `全部知识库（${n} 个库合计）`;
            }
            const id = (stats.value?.kbIds || [])[0];
            const kb = knowledgeBases.value.find((k) => k.id === id);
            return kb ? `仅 ${kb.name}` : '单个知识库';
        });
        const filteredSearchResults = computed(() => searchResults.value.filter((node) => selectedNodeTypes.value.includes(node.type)));
        const filteredTraversalNodes = computed(() => traversalResult.value?.nodes.filter((node) => selectedNodeTypes.value.includes(node.type)) ?? []);
        const normalizeNodeId = (id) => id.replace(/\\/g, '/');
        const getShortNodeId = (id) => {
            const [pathPart, heading] = id.split('#', 2);
            const segments = normalizeNodeId(pathPart).split('/').filter(Boolean);
            const shortPath = segments.slice(Math.max(segments.length - 2, 0)).join('/');
            const base = shortPath || pathPart;
            return heading ? `${base}#${heading}` : base;
        };
        const renderNodeIdCell = (id) => h('span', {
            title: id,
            class: 'graph-node-id'
        }, getShortNodeId(id));
        const nodeColumns = [
            { title: 'ID', key: 'id', render: (row) => renderNodeIdCell(row.id) },
            { title: '标题', key: 'title' },
            {
                title: '类型',
                key: 'type',
                width: 100,
                render: (row) => {
                    const meta = nodeTypeMeta[row.type] ?? { label: row.type, tagType: 'default' };
                    return h(NTag, { size: 'small', type: meta.tagType }, () => meta.label);
                }
            },
            {
                title: '操作',
                key: 'actions',
                width: 80,
                render: (row) => h('a', {
                    style: 'cursor:pointer;color:#63e2b7',
                    onClick: () => {
                        nodeId.value = row.id;
                        loadNeighbors(row.id);
                    }
                }, '遍历')
            }
        ];
        const edgeColumns = [
            { title: '来源', key: 'fromId', render: (row) => renderNodeIdCell(row.fromId) },
            { title: '目标', key: 'toId', render: (row) => renderNodeIdCell(row.toId) },
            {
                title: '类型',
                key: 'type',
                width: 100,
                render: (row) => {
                    const typeMap = {
                        wikilink: 'info',
                        embed: 'warning',
                        tag: 'success'
                    };
                    return h(NTag, { size: 'small', type: typeMap[row.type] ?? 'default' }, () => row.type);
                }
            },
            { title: '行号', key: 'lineNumber', width: 70 }
        ];
        const searchNodes = async () => {
            if (!searchQuery.value.trim())
                return;
            searching.value = true;
            try {
                const res = await graphApi.search(searchQuery.value.trim(), 10, getActiveKbId());
                searchResults.value = res.data;
            }
            catch {
                message.error('搜索失败');
            }
            finally {
                searching.value = false;
            }
        };
        const loadNeighbors = async (id) => {
            if (!id.trim())
                return;
            traversing.value = true;
            traversalResult.value = null;
            try {
                const res = await graphApi.neighbors(id.trim(), depth.value, undefined, getActiveKbId());
                traversalResult.value = res.data;
            }
            catch {
                message.error('遍历失败，节点可能不存在');
            }
            finally {
                traversing.value = false;
            }
        };
        const loadStats = async () => {
            statsLoading.value = true;
            try {
                const res = await graphApi.stats(getActiveKbId());
                // 后端返回信封 {scope, kbIds, nodeCount..., knowledgeBases[]}；
                // 直接整体替换，保留 scope/明细用于「作用域可见」。
                stats.value = { ...stats.value, ...(res.data || {}) };
            }
            catch {
                // ignore
            }
            finally {
                statsLoading.value = false;
            }
        };
        // 手动添加实体与关系
        const showAddModal = ref(false);
        const addTargetType = ref('node'); // 'node' | 'edge'
        const newNodeForm = ref({ id: '', title: '', type: 'entity' });
        const newEdgeForm = ref({ fromId: '', toId: '', type: 'related' });
        const savingGraphItem = ref(false);

        const handleCreateNode = async () => {
            if (!newNodeForm.value.id.trim()) {
                message.error('实体 ID 不能为空');
                return;
            }
            savingGraphItem.value = true;
            try {
                await graphApi.createOrUpdateNode({
                    id: newNodeForm.value.id.trim(),
                    title: newNodeForm.value.title?.trim() || newNodeForm.value.id.trim(),
                    type: newNodeForm.value.type || 'entity'
                }, getActiveKbId());
                message.success('实体节点已创建/更新');
                showAddModal.value = false;
                newNodeForm.value = { id: '', title: '', type: 'entity' };
                await loadStats();
            } catch (err) {
                message.error('保存实体失败: ' + (err.response?.data?.error || err.message));
            } finally {
                savingGraphItem.value = false;
            }
        };

        const handleCreateEdge = async () => {
            if (!newEdgeForm.value.fromId.trim() || !newEdgeForm.value.toId.trim()) {
                message.error('源实体与目标实体 ID 均不能为空');
                return;
            }
            savingGraphItem.value = true;
            try {
                await graphApi.createEdge({
                    fromId: newEdgeForm.value.fromId.trim(),
                    toId: newEdgeForm.value.toId.trim(),
                    type: newEdgeForm.value.type?.trim() || 'related'
                }, getActiveKbId());
                message.success('关系边已创建');
                showAddModal.value = false;
                newEdgeForm.value = { fromId: '', toId: '', type: 'related' };
                await loadStats();
                if (traversalResult.value) {
                    await loadNeighbors(traversalResult.value.rootId);
                }
            } catch (err) {
                message.error('创建关系失败: ' + (err.response?.data?.error || err.message));
            } finally {
                savingGraphItem.value = false;
            }
        };

        const handleDeleteNode = async (nodeIdToDelete) => {
            try {
                await graphApi.deleteNode(nodeIdToDelete, getActiveKbId());
                message.success('实体已删除');
                await loadStats();
                if (traversalResult.value && traversalResult.value.rootId === nodeIdToDelete) {
                    traversalResult.value = null;
                } else if (traversalResult.value) {
                    await loadNeighbors(traversalResult.value.rootId);
                }
                if (searchQuery.value) {
                    await searchNodes();
                }
            } catch (err) {
                message.error('删除实体失败: ' + (err.response?.data?.error || err.message));
            }
        };

        const handleDeleteEdge = async (edge) => {
            try {
                await graphApi.deleteEdge(edge.fromId, edge.toId, edge.type, getActiveKbId());
                message.success('关系边已删除');
                await loadStats();
                if (traversalResult.value) {
                    await loadNeighbors(traversalResult.value.rootId);
                }
            } catch (err) {
                message.error('删除边失败: ' + (err.response?.data?.error || err.message));
            }
        };

        const isAllScope = computed(() => selectedKbId.value === '__all__' || !getActiveKbId());

        const benchmarkExpanded = ref(false);
        const benchmarkRunning = ref(false);
        const benchmarkDocId = ref(null);
        const benchmarkStrategies = ref(['exact', 'balanced_plus', 'balanced', 'fast']);
        const benchmarkTier = ref('auto');
        const benchmarkResult = ref(null);

        const toggleBenchmarkPanel = async () => {
            benchmarkExpanded.value = !benchmarkExpanded.value;
            if (benchmarkExpanded.value && !isAllScope.value && visualDocOptions.value.length === 0) {
                await loadVisualDocuments();
            }
        };

        const runStrategyBenchmark = async () => {
            const kbId = getActiveKbId();
            if (!kbId) {
                message.warning('请先选择具体物理知识库再运行对比测试');
                return;
            }
            if (!benchmarkDocId.value) {
                message.warning('请先选择一篇测试文档');
                return;
            }
            if (!benchmarkStrategies.value.length) {
                message.warning('请至少勾选一种构图策略');
                return;
            }
            benchmarkRunning.value = true;
            try {
                const res = await graphApi.benchmark({
                    kbId,
                    documentId: benchmarkDocId.value,
                    strategies: benchmarkStrategies.value,
                    tier: benchmarkTier.value
                });
                benchmarkResult.value = res.data;
                message.success(`策略对比测试完成：${res.data?.title || ''}`);
            } catch (err) {
                message.error('对比测试失败: ' + (err.response?.data?.error || err.message));
            } finally {
                benchmarkRunning.value = false;
            }
        };

        const rebuildStrategy = ref('auto');
        const rebuildStrategyOptions = [
            { label: '自适应 (按文档智能匹配)', value: 'auto' },
            { label: '全量逐段精抽 (100% 召回)', value: 'exact' },
            { label: '密度分层 + 残差补抽 (高召回)', value: 'balanced_plus' },
            { label: '密度分层 + 词典匹配 (推荐)', value: 'balanced' },
            { label: '稀疏采样 + 词典匹配 (极速)', value: 'fast' },
            { label: '仅结构与双链 (跳过 NER)', value: 'structure_only' }
        ];
        const rebuildTier = ref('auto');
        const rebuildTierOptions = [
            { label: '自适应配额 (按字数自动)', value: 'auto' },
            { label: '紧凑核心 (≤300 实体)', value: 'compact' },
            { label: '标准均衡 (≤800 实体)', value: 'standard' },
            { label: '深度大文档 (≤2400 实体)', value: 'deep' }
        ];

        const startRebuild = async (force = false) => {
            rebuilding.value = true;
            rebuildDetail.value = '';
            try {
                const startRes = await graphApi.rebuild(getActiveKbId(), force, rebuildStrategy.value, rebuildTier.value);
                const jobId = startRes.data?.jobId;
                const usedStrategy = startRes.data?.strategy || rebuildStrategy.value;
                const usedTier = startRes.data?.tier || rebuildTier.value;
                message.info(`图谱重建已启动（策略: ${usedStrategy} · 档位: ${usedTier}）`);
                rebuildPollTimer = setInterval(async () => {
                    try {
                        if (jobId) {
                            try {
                                const jobRes = await indexJobsApi.getJob(jobId);
                                const job = jobRes.data;
                                if (job) {
                                    rebuildDetail.value = job.currentFile
                                        ? `${job.currentFile} (${job.processedFiles || 0}/${job.totalFiles || 0})`
                                        : `进度: ${job.progressPercent || 0}%`;
                                }
                            } catch { }
                        }
                        const res = await graphApi.rebuildStatus();
                        const tel = res.data?.telemetry;
                        if (tel && res.data?.isRebuilding) {
                            const eta = tel.etaSeconds > 0 ? ` · 预计剩余 ${tel.etaSeconds}s` : '';
                            const speed = tel.docsPerSecond > 0 ? ` · ${tel.docsPerSecond} 篇/秒` : '';
                            const filePart = tel.currentFile ? ` · ${tel.currentFile}` : '';
                            rebuildDetail.value = `${tel.percent || 0}% (${tel.processedFiles || 0}/${tel.totalFiles || 0}${speed}${eta}${filePart})`;
                        }
                        if (!res.data.isRebuilding) {
                            clearInterval(rebuildPollTimer);
                            rebuildPollTimer = null;
                            rebuilding.value = false;
                            rebuildDetail.value = '';
                            await loadStats();
                            if (tel && tel.processedFiles > 0) {
                                const skipText = tel.skippedFiles > 0 ? `，跳过未变更 ${tel.skippedFiles} 篇` : '';
                                message.success(`图谱重建完成：处理 ${tel.processedFiles} 篇${skipText}，${tel.totalNodes || 0} 节点 / ${tel.totalEdges || 0} 边（${tel.docsPerSecond || 0} 篇/秒）`);
                            } else {
                                message.success('图谱重建完成');
                            }
                            loadVisualDocuments();
                            loadVisualGraph();
                        }
                    }
                    catch {
                        // ignore poll errors
                    }
                }, 2000);
            }
            catch (err) {
                rebuilding.value = false;
                rebuildDetail.value = '';
                message.error(err.response?.data?.error || '重建失败');
            }
        };
        // ── Obsidian 风格交互式关系图谱画布状态 ──
        const graphCanvasRef = ref(null);
        let graphRenderer = null;
        const visualPanelExpanded = ref(false);
        const visualLoading = ref(false);
        const visualState = ref('idle');
        const visualStats = ref({ nodes: 0, edges: 0, totalMatching: 0, truncated: false });
        const selectedVisualNode = ref(null);
        const hoveredVisualNode = ref(null);
        const isVisualFullscreen = ref(false);
        const visualDocFilter = ref(null);
        const visualDocOptions = ref([]);
        const visualPathPrefix = ref('');
        const visualIncludeHeadings = ref(false);
        const visualIncludeOrphans = ref(false);
        const visualMaxNodes = ref(800);
        const visualEngine = ref('auto');
        const visualActiveEngine = ref('webgl');
        const visualSizingMode = ref('weight');
        const visualFocusMode = ref('highlight');
        const visualFocusDepth = ref(1);
        const visualSizingOptions = [
            { label: '按权重大小', value: 'weight' },
            { label: '按连接度', value: 'degree' }
        ];
        const visualEngineOptions = [
            { label: '自动 (WebGL)', value: 'auto' },
            { label: 'WebGL GPU', value: 'webgl' },
            { label: 'Canvas 2D', value: 'canvas2d' }
        ];
        const visualMaxNodesOptions = [
            { label: '300 节点', value: 300 },
            { label: '800 节点', value: 800 },
            { label: '1500 节点', value: 1500 },
            { label: '3000 节点', value: 3000 },
            { label: '5000 节点', value: 5000 },
            { label: '10000 节点', value: 10000 }
        ];

        const ensureGraphRenderer = () => {
            if (graphRenderer || !graphCanvasRef.value) return;
            const isLight = typeof document !== 'undefined' && document.body?.classList?.contains('light-theme');
            const created = createGraphRenderer(graphCanvasRef.value, {
                engine: visualEngine.value,
                dark: !isLight,
                onSelectNode: (node) => {
                    selectedVisualNode.value = node;
                    if (!node && visualFocusMode.value === 'isolate') {
                        visualFocusMode.value = 'highlight';
                        graphRenderer?.setFocusMode('highlight', 1);
                    }
                },
                onHoverNode: (node) => {
                    hoveredVisualNode.value = node;
                },
                onActivateNode: (node) => {
                    if (!node) return;
                    // 双击任意节点（含文档、章节、实体）：统一在 仅看1跳 -> 2跳扩展 -> 显示全图 之间循环切换
                    // 打开阅读器统一由右下角悬浮卡「在阅读器中打开」按钮触发，避免误触跳转
                    const isSameFocused = selectedVisualNode.value?.id === node.id;
                    selectedVisualNode.value = node;
                    if (graphRenderer) graphRenderer.selectedNode = node;
                    cycleVisualFocusMode(!isSameFocused);
                },
                onStateChange: (state) => {
                    visualState.value = state;
                }
            });
            graphRenderer = created.renderer;
            visualActiveEngine.value = created.engineName;
        };

        const loadVisualDocuments = async () => {
            try {
                const res = await graphApi.view({
                    kbId: getActiveKbId(),
                    types: 'document',
                    includeHeadings: false,
                    includeOrphans: true,
                    maxNodes: 300
                });
                const docs = res.data?.nodes || [];
                visualDocOptions.value = docs.map(d => ({
                    label: `${d.title} (${d.degree})`,
                    value: d.id
                }));
            } catch {
                visualDocOptions.value = [];
            }
        };

        const loadVisualGraph = async () => {
            if (!visualPanelExpanded.value) return;
            visualLoading.value = true;
            try {
                await nextTick();
                ensureGraphRenderer();
                const res = await graphApi.view({
                    kbId: getActiveKbId(),
                    documentId: visualDocFilter.value || undefined,
                    pathPrefix: visualPathPrefix.value?.trim() || undefined,
                    types: selectedNodeTypes.value?.length ? selectedNodeTypes.value.join(',') : undefined,
                    includeHeadings: visualIncludeHeadings.value,
                    includeOrphans: visualIncludeOrphans.value,
                    maxNodes: visualMaxNodes.value
                });
                const nodes = res.data?.nodes || [];
                const edges = res.data?.edges || [];
                visualStats.value = {
                    nodes: nodes.length,
                    edges: edges.length,
                    totalMatching: res.data?.totalMatchingNodes ?? nodes.length,
                    truncated: Boolean(res.data?.truncated)
                };
                const prevSelectedId = selectedVisualNode.value?.id || null;
                const prevFocusMode = visualFocusMode.value;
                const prevFocusDepth = visualFocusDepth.value;
                const reconciled = reconcileGraphSelectionAfterReload({
                    nodes,
                    prevSelectedId,
                    prevFocusMode,
                    prevFocusDepth
                });
                graphRenderer?.setData(nodes, edges, {
                    preserveSelectionId: reconciled.selectedNode?.id || null,
                    focusMode: reconciled.focusMode,
                    focusDepth: reconciled.focusDepth
                });
                selectedVisualNode.value = reconciled.selectedNode;
                visualFocusMode.value = reconciled.focusMode;
                visualFocusDepth.value = reconciled.focusDepth;
            } catch (err) {
                message.error('加载关系图谱视图失败: ' + (err.response?.data?.error || err.message));
            } finally {
                visualLoading.value = false;
            }
        };

        const reheatVisualGraph = () => graphRenderer?.reheat();
        const fitVisualGraph = () => graphRenderer?.fitToView(true);
        const allVisualTypes = ['document', 'heading', 'person', 'location', 'org', 'term', 'tag'];
        let skipNextVisualReload = false;
        let typeFilterDirtyInIsolate = false;

        const syncHiddenTypesToRenderer = (activeTypes) => {
            const activeSet = new Set(activeTypes || []);
            const hidden = allVisualTypes.filter(t => !activeSet.has(t));
            graphRenderer?.setHiddenTypes(hidden);
        };

        const setVisualFocusMode = (mode, targetDepth = 1) => {
            const nextMode = mode === 'isolate' ? 'isolate' : 'highlight';
            visualFocusMode.value = nextMode;
            visualFocusDepth.value = targetDepth;
            if (nextMode !== 'isolate') {
                graphRenderer?.setHiddenTypes([]);
                if (typeFilterDirtyInIsolate) {
                    typeFilterDirtyInIsolate = false;
                    if (!selectedNodeTypes.value || selectedNodeTypes.value.length === 0) {
                        selectedNodeTypes.value = nodeTypeOptions.map(o => o.value);
                    } else {
                        loadVisualGraph();
                    }
                }
            } else {
                syncHiddenTypesToRenderer(
                    visualIncludeHeadings.value
                        ? [...selectedNodeTypes.value, ...(selectedNodeTypes.value.includes('heading') ? [] : [])]
                        : selectedNodeTypes.value
                );
            }
            graphRenderer?.setFocusMode(visualFocusMode.value, visualFocusDepth.value);
        };
        const exitIsolateMode = () => setVisualFocusMode('highlight', 1);
        const cycleVisualFocusMode = (forceReset = false) => {
            if (forceReset || visualFocusMode.value !== 'isolate') {
                setVisualFocusMode('isolate', 1);
            } else if (visualFocusDepth.value === 1) {
                setVisualFocusMode('isolate', 2);
            } else {
                exitIsolateMode();
            }
        };
        watch(visualSizingMode, (mode) => {
            graphRenderer?.setSizingMode(mode);
        });
        const toggleVisualFullscreen = () => {
            isVisualFullscreen.value = !isVisualFullscreen.value;
            nextTick(() => {
                graphRenderer?.resize();
                graphRenderer?.fitToView(true);
            });
        };
        const resetVisualFilters = () => {
            typeFilterDirtyInIsolate = false;
            graphRenderer?.setHiddenTypes([]);
            visualDocFilter.value = null;
            visualPathPrefix.value = '';
            visualIncludeHeadings.value = false;
            selectedNodeTypes.value = nodeTypeOptions.map(o => o.value);
            loadVisualGraph();
        };
        const toggleVisualNodeType = (type) => {
            const cur = Array.isArray(selectedNodeTypes.value) ? [...selectedNodeTypes.value] : [];
            const idx = cur.indexOf(type);
            const inIsolate = visualFocusMode.value === 'isolate' && Boolean(selectedVisualNode.value);
            if (idx >= 0) {
                if (inIsolate || cur.length > 1) cur.splice(idx, 1);
            } else {
                cur.push(type);
            }
            if (inIsolate) {
                skipNextVisualReload = true;
                typeFilterDirtyInIsolate = true;
                selectedNodeTypes.value = cur;
                syncHiddenTypesToRenderer(cur);
            } else {
                selectedNodeTypes.value = cur;
            }
        };

        const neighborFocusOptions = [
            { label: '全部邻居', key: 'all', value: 'all' },
            { label: '仅看章节', key: 'heading', value: 'heading' },
            { label: '仅看人名', key: 'person', value: 'person' },
            { label: '仅看地名', key: 'location', value: 'location' },
            { label: '仅看机构', key: 'org', value: 'org' },
            { label: '仅看术语', key: 'term', value: 'term' },
            { label: '仅看文档', key: 'document', value: 'document' },
            { label: '仅看标签', key: 'tag', value: 'tag' }
        ];
        const neighborFocusLabel = computed(() => {
            const found = neighborFocusOptions.find(o => o.value === neighborFocusValue.value);
            return found ? found.label : '全部邻居';
        });
        const neighborFocusValue = computed({
            get: () => {
                const cur = selectedNodeTypes.value || [];
                if (cur.length === 1 && allVisualTypes.includes(cur[0])) return cur[0];
                return 'all';
            },
            set: async (val) => {
                if (!selectedVisualNode.value) return;
                if (visualFocusMode.value !== 'isolate') {
                    setVisualFocusMode('isolate', 1);
                }
                if (val === 'heading' && !visualIncludeHeadings.value) {
                    skipNextVisualReload = true;
                    visualIncludeHeadings.value = true;
                    await loadVisualGraph();
                }
                const nextTypes = val === 'all' ? nodeTypeOptions.map(o => o.value) : [val];
                skipNextVisualReload = true;
                typeFilterDirtyInIsolate = val !== 'all';
                selectedNodeTypes.value = nextTypes;
                if (val === 'all') {
                    graphRenderer?.setHiddenTypes([]);
                } else {
                    syncHiddenTypesToRenderer(nextTypes);
                }
            }
        });
        const visualNodeCardCollapsed = ref(false);
        watch(selectedVisualNode, () => {
            visualNodeCardCollapsed.value = false;
        });
        const openSelectedVisualNode = () => {
            const n = selectedVisualNode.value;
            if (!n) return;
            if (n.type === 'document') {
                router.push({ name: 'Reader', query: { path: n.id } }).catch(() => {});
            } else if (n.type === 'heading' && n.id.includes('#')) {
                const [docPath, headingPart] = n.id.split('#', 2);
                router.push({ name: 'Reader', query: { path: docPath, heading: n.title || headingPart || '' } }).catch(() => {});
            } else {
                nodeId.value = n.id;
                loadNeighbors(n.id);
            }
        };

        const toggleVisualPanel = () => {
            visualPanelExpanded.value = !visualPanelExpanded.value;
            if (visualPanelExpanded.value) {
                nextTick(async () => {
                    if (visualDocOptions.value.length === 0) {
                        await loadVisualDocuments();
                    }
                    loadVisualGraph();
                });
            } else {
                isVisualFullscreen.value = false;
                if (graphRenderer) {
                    graphRenderer.destroy();
                    graphRenderer = null;
                }
            }
        };

        watch(() => indexStore.isIndexing, (now, prev) => {
            if (prev === true && now === false) {
                loadStats();
                if (visualPanelExpanded.value) {
                    loadVisualDocuments();
                    loadVisualGraph();
                }
            }
        });
        watch(selectedKbId, () => {
            searchResults.value = [];
            traversalResult.value = null;
            visualDocFilter.value = null;
            benchmarkDocId.value = null;
            benchmarkResult.value = null;
            loadStats();
            if (visualPanelExpanded.value || (benchmarkExpanded.value && !isAllScope.value)) {
                loadVisualDocuments();
            } else {
                visualDocOptions.value = [];
            }
            if (visualPanelExpanded.value) {
                loadVisualGraph();
            }
        });
        watch([visualDocFilter, visualIncludeHeadings, visualIncludeOrphans, visualMaxNodes, selectedNodeTypes], () => {
            if (skipNextVisualReload) {
                skipNextVisualReload = false;
                return;
            }
            if (visualPanelExpanded.value) loadVisualGraph();
        });
        watch(visualEngine, () => {
            if (graphRenderer) {
                graphRenderer.destroy();
                graphRenderer = null;
            }
            if (visualPanelExpanded.value) loadVisualGraph();
        });
        onMounted(async () => {
            await indexStore.connect();
            await loadKnowledgeBases();
            await loadStats();
        });
        onUnmounted(() => {
            if (rebuildPollTimer)
                clearInterval(rebuildPollTimer);
            if (graphRenderer) {
                graphRenderer.destroy();
                graphRenderer = null;
            }
        });
        const blockSelectedVisualNodeAsStopword = async () => {
            const node = selectedVisualNode.value;
            if (!node || !node.title) return;
            try {
                const groupsRes = await nerCurationApi.getGroups();
                const groups = groupsRes?.data ?? groupsRes;
                const targetGroup = Array.isArray(groups) && groups.length > 0 ? groups[0] : null;
                if (!targetGroup) {
                    router.push('/ner-curation');
                    return;
                }
                await nerCurationApi.upsertRulesBatch([{
                    groupId: targetGroup.id,
                    ruleType: 'stopword',
                    pattern: node.title,
                    priority: 200,
                    isEnabled: true
                }]);
                const kbId = getActiveKbId();
                if (kbId && kbId !== '__all__') {
                    await nerCurationApi.applyInPlace(kbId);
                }
                message.success(`已将 "${node.title}" 加入停用词并即时生效`);
                selectedVisualNode.value = null;
                await loadVisualGraph();
            } catch (e) {
                message.error('屏蔽失败: ' + (e?.message || e));
            }
        };
        const openNerCuration = () => router.push('/ner-curation');
        const __returned__ = {
            blockSelectedVisualNodeAsStopword, openNerCuration,
            nodeTypeMeta, nodeTypeOptions, NODE_PALETTE, message, indexStore, searchQuery, nodeId, depth,
            graphCanvasRef, visualPanelExpanded, toggleVisualPanel, visualLoading, visualState, visualStats, selectedVisualNode, hoveredVisualNode, isVisualFullscreen,
            visualDocFilter, visualDocOptions, visualPathPrefix, visualIncludeHeadings, visualIncludeOrphans,
            visualNodeCardCollapsed,
            visualMaxNodes, visualMaxNodesOptions, visualEngine, visualActiveEngine, visualEngineOptions,
            visualSizingMode, visualSizingOptions, visualFocusMode, visualFocusDepth, setVisualFocusMode, exitIsolateMode, cycleVisualFocusMode,
            neighborFocusOptions, neighborFocusValue, neighborFocusLabel,
            loadVisualGraph, reheatVisualGraph, fitVisualGraph, toggleVisualFullscreen, resetVisualFilters, toggleVisualNodeType, openSelectedVisualNode,
            searching, traversing, statsLoading, rebuilding, rebuildDetail, rebuildStrategy, rebuildStrategyOptions, rebuildTier, rebuildTierOptions, selectedNodeTypes,
            isAllScope, benchmarkExpanded, benchmarkRunning, benchmarkDocId, benchmarkStrategies, benchmarkTier, benchmarkResult, toggleBenchmarkPanel, runStrategyBenchmark,
            knowledgeBases, selectedKbId, kbSpecMap, kbOptions, loadKnowledgeBases, getActiveKbId, scopeLabel,
            get rebuildPollTimer() { return rebuildPollTimer; }, set rebuildPollTimer(v) { rebuildPollTimer = v; },
            searchResults, traversalResult, stats, filteredSearchResults, filteredTraversalNodes,
            normalizeNodeId, getShortNodeId, renderNodeIdCell, nodeColumns, edgeColumns,
            searchNodes, loadNeighbors, loadStats, startRebuild,
            showAddModal, addTargetType, newNodeForm, newEdgeForm, savingGraphItem,
            handleCreateNode, handleCreateEdge, handleDeleteNode, handleDeleteEdge,
            get AddOutline() { return AddOutline; }, get TrashOutline() { return TrashOutline; },
            get NIcon() { return NIcon; }, get NPopconfirm() { return NPopconfirm; },
            get NTag() { return NTag; }, get NSelect() { return NSelect; },
            get RefreshOutline() { return RefreshOutline; }, get LayersOutline() { return LayersOutline; }
        };
        return __returned__;
    }
});

component.template = `
  <div class="graph-view">
    <n-space vertical size="large">
      <!-- Target KnowledgeBase Selector Bar -->
      <n-card size="small">
        <n-space align="center" justify="space-between" :wrap="true">
          <n-space align="center" :size="12" :wrap="true" style="max-width: 100%;">
            <n-icon :component="LayersOutline" size="20" />
            <n-text strong>目标知识库图谱：</n-text>
            <n-select
              v-model:value="selectedKbId"
              :options="kbOptions"
              style="width: min(320px, 72vw);"
              size="small"
              placeholder="选择查看或重建图谱的知识库"
            />
          </n-space>
          <n-tag type="info" size="small" round secondary>
            物理知识库专属图谱存储 (graph_nodes / graph_edges)
          </n-tag>
        </n-space>
      </n-card>

      <n-card :bordered="false" style="padding: 0">
        <n-space justify="space-between" align="center" :wrap="true">
          <n-grid cols="2 s:4 m:7" responsive="screen" :x-gap="12" :y-gap="10" style="flex: 1; min-width: 0;">
            <n-grid-item>
              <n-statistic label="节点总数" :value="stats.nodeCount" />
              <n-ellipsis style="max-width: 100%; font-size: 11px; color: var(--n-text-color-3, #999); margin-top: 2px;" :title="scopeLabel">
                {{ scopeLabel }}
              </n-ellipsis>
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="文档节点" :value="stats.docCount" />
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="标签节点" :value="stats.tagCount" />
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="标题节点" :value="stats.headingCount" />
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="外链节点" :value="stats.externalCount" />
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="实体 (NER)" :value="Math.max(0, stats.nodeCount - stats.docCount - stats.tagCount - stats.headingCount - stats.externalCount)" />
            </n-grid-item>
            <n-grid-item>
              <n-statistic label="边数" :value="stats.edgeCount" />
            </n-grid-item>
          </n-grid>
          <n-space align="center">
            <n-button
              circle
              :loading="statsLoading"
              @click="loadStats"
              title="刷新统计"
            >
              <template #icon><n-icon :component="RefreshOutline" /></template>
            </n-button>
            <template v-if="!isAllScope">
              <n-button type="primary" size="small" @click="showAddModal = true">
                <template #icon><n-icon :component="AddOutline" /></template>
                手动干预实体/关系
              </n-button>
              <n-select
                v-model:value="rebuildStrategy"
                :options="rebuildStrategyOptions"
                size="small"
                :disabled="rebuilding"
                style="width: 210px;"
              />
              <n-select
                v-model:value="rebuildTier"
                :options="rebuildTierOptions"
                size="small"
                :disabled="rebuilding"
                style="width: 175px;"
              />
              <n-popconfirm @positive-click="() => startRebuild(false)">
                <template #trigger>
                  <n-button
                    type="warning"
                    size="small"
                    :loading="rebuilding"
                    :disabled="rebuilding"
                  >
                    {{ rebuilding ? '重建中…' : '增量重建' }}
                  </n-button>
                </template>
                增量重建仅重算变更或新增文档并清理孤儿节点，无需 GPU。确认吗？
              </n-popconfirm>
              <n-popconfirm @positive-click="() => startRebuild(true)">
                <template #trigger>
                  <n-button
                    size="small"
                    secondary
                    :disabled="rebuilding"
                  >
                    强制全量
                  </n-button>
                </template>
                将清空当前图谱并全量重新抽取所有文档的标题、链接与 NER 实体。确认吗？
              </n-popconfirm>
            </template>
            <n-tag v-else type="default" size="small" :bordered="false">
              全部知识库为聚合只读视图，切换至具体知识库后可执行构图与编辑
            </n-tag>
          </n-space>
        </n-space>
        <n-text v-if="rebuilding" type="warning" style="font-size: 12px; margin-top: 4px">
          图谱重建中{{ rebuildDetail ? ' (' + rebuildDetail + ')' : '，完成后自动刷新统计…' }}
        </n-text>
        <n-text v-else-if="indexStore.isIndexing" type="warning" style="font-size: 12px; margin-top: 4px">
          索引正在进行，完成后将自动刷新…
        </n-text>
        <n-alert
          v-if="stats.docCount > 0 && (stats.nodeCount - stats.docCount - stats.tagCount - stats.headingCount - stats.externalCount) <= 0"
          type="info"
          closable
          style="margin-top: 10px"
          title="可激活人物/地名/机构实体图谱"
        >
          检测到当前知识库图谱尚未包含 NER 命名实体节点，点击上方「重建图谱」即可自动抽取所有文档的人物、地名、门派/机构与段落共现关系。
        </n-alert>
      </n-card>

      <!-- 构图策略沙箱对比测试模块（默认折叠，零首屏资源占用） -->
      <n-card size="small">
        <template #header>
          <n-space align="center" :size="8">
            <span>🧪 构图策略对比测试（沙箱）</span>
            <n-tag size="small" :bordered="false">纯内存评测 · 不污染正式图谱库</n-tag>
          </n-space>
        </template>
        <template #header-extra>
          <n-button size="tiny" :type="benchmarkExpanded ? 'default' : 'primary'" secondary @click="toggleBenchmarkPanel">
            {{ benchmarkExpanded ? '收起测试' : '展开对比测试' }}
          </n-button>
        </template>

        <div v-if="!benchmarkExpanded" style="padding: 4px 0;">
          <n-text depth="3" style="font-size: 12px;">
            支持选择单篇文档与实体配额档位，横向对比「全量逐段精抽 / 密度+残差补抽 / 密度+词典匹配 / 稀疏极速」的构图耗时、吞吐率与实体召回差异。
          </n-text>
        </div>

        <n-space v-if="benchmarkExpanded" vertical :size="12">
          <n-alert v-if="isAllScope" type="info" :bordered="false">
            请先在顶部「目标知识库图谱」选择具体物理知识库，再挑选测试文档进行策略对比。
          </n-alert>
          <template v-else>
            <div style="display: flex; flex-wrap: wrap; gap: 10px; align-items: center;">
              <n-select
                v-model:value="benchmarkDocId"
                :options="visualDocOptions"
                filterable
                clearable
                placeholder="选择测试文档（如 天龙八部 / 连城诀）"
                size="small"
                style="width: 280px;"
              />
              <n-select
                v-model:value="benchmarkTier"
                :options="rebuildTierOptions"
                size="small"
                style="width: 175px;"
              />
              <n-checkbox-group v-model:value="benchmarkStrategies">
                <n-space :size="10">
                  <n-checkbox value="exact" label="全量精抽 (exact)" />
                  <n-checkbox value="balanced_plus" label="密度+残差 (balanced_plus)" />
                  <n-checkbox value="balanced" label="密度+词典 (balanced)" />
                  <n-checkbox value="fast" label="稀疏极速 (fast)" />
                </n-space>
              </n-checkbox-group>
              <n-button
                type="primary"
                size="small"
                :loading="benchmarkRunning"
                :disabled="!benchmarkDocId || benchmarkRunning"
                @click="runStrategyBenchmark"
              >
                {{ benchmarkRunning ? '串行评测中…' : '开始对比测试' }}
              </n-button>
            </div>

            <div v-if="benchmarkResult" style="margin-top: 4px; width: 100%; min-width: 0;">
              <n-text depth="3" style="font-size: 12px; display: block; margin-bottom: 8px;">
                文档：<strong>{{ benchmarkResult.title }}</strong> · 画像 <strong>{{ benchmarkResult.documentProfile }}</strong> · 配额档位 <strong>{{ benchmarkResult.tier }}</strong> (≤{{ benchmarkResult.quotaLimit }}) · {{ benchmarkResult.charCount.toLocaleString() }} 字 · {{ benchmarkResult.lineCount.toLocaleString() }} 行 · {{ benchmarkResult.chapterCount }} 章节 · 文本提取 {{ benchmarkResult.extractMs }} ms
              </n-text>
              <div style="width: 100%; overflow-x: auto;">
                <n-table size="small" :bordered="true" :single-line="false" style="min-width: 860px;">
                  <thead>
                    <tr style="white-space: nowrap;">
                      <th>构图策略</th>
                      <th>NER 耗时</th>
                      <th>提速倍数</th>
                      <th>吞吐 (字/秒)</th>
                      <th>实体数</th>
                      <th>共现边</th>
                      <th>章节关联</th>
                      <th>召回率 (vs 全量)</th>
                      <th style="min-width: 220px;">相对全量缺失实体 (Top-10)</th>
                    </tr>
                  </thead>
                  <tbody>
                    <tr v-for="row in benchmarkResult.results" :key="row.strategy">
                      <td style="white-space: nowrap;">
                        <n-tag size="small" :type="row.strategy === 'exact' ? 'info' : (row.strategy === 'balanced_plus' || row.strategy === 'balanced' ? 'success' : 'warning')" :bordered="false">
                          {{ row.strategy }} ({{ row.strategyName }})
                        </n-tag>
                      </td>
                      <td style="white-space: nowrap;"><strong>{{ row.nerMs }} ms</strong></td>
                      <td style="white-space: nowrap;">{{ row.speedupVsExact }}x</td>
                      <td style="white-space: nowrap;">{{ row.charsPerSecond.toLocaleString() }}</td>
                      <td style="white-space: nowrap;">{{ row.entityCount }}</td>
                      <td style="white-space: nowrap;">{{ row.cooccurrenceCount }}</td>
                      <td style="white-space: nowrap;">{{ row.chapterEdgeCount }}</td>
                      <td style="white-space: nowrap;">
                        <n-tag size="small" :type="row.recallVsExact >= 95 ? 'success' : (row.recallVsExact >= 85 ? 'warning' : 'error')" :bordered="false">
                          {{ row.recallVsExact }}%
                        </n-tag>
                      </td>
                      <td style="min-width: 220px; max-width: 280px;">
                        <n-text v-if="!row.missedEntities || row.missedEntities.length === 0" depth="3" style="font-size: 12px;">无缺失</n-text>
                        <n-space v-else :size="4" wrap>
                          <n-tag v-for="m in row.missedEntities" :key="m.name" size="tiny" :bordered="false">
                            {{ m.name }}({{ m.frequency }})
                          </n-tag>
                        </n-space>
                      </td>
                    </tr>
                  </tbody>
                </n-table>
              </div>
            </div>
          </template>
        </n-space>
      </n-card>

      <!-- Obsidian 风格可视化关系图谱画布 -->
      <n-card size="small">
        <template #header>
          <n-space align="center" :size="8" wrap>
            <span>🕸️ 可视化关系图谱</span>
            <template v-if="visualPanelExpanded">
              <n-tag size="small" type="info" :bordered="false">
                {{ visualStats.nodes }} 节点 / {{ visualStats.edges }} 边
              </n-tag>
              <n-tag size="small" :type="visualActiveEngine === 'webgl' ? 'success' : 'default'" :bordered="false">
                {{ visualActiveEngine === 'webgl' ? 'WebGL GPU' : 'Canvas 2D' }}
              </n-tag>
              <n-tag v-if="visualStats.truncated" size="small" type="warning" :bordered="false">
                已按度数 Top-N 裁剪（匹配 {{ visualStats.totalMatching }}）
              </n-tag>
            </template>
            <n-tag v-else size="small" :bordered="false">默认已折叠（按需加载）</n-tag>
          </n-space>
        </template>
        <template #header-extra>
          <n-space :size="6" wrap>
            <template v-if="visualPanelExpanded">
              <n-button v-if="visualDocFilter || visualPathPrefix" size="tiny" type="info" secondary @click="resetVisualFilters">🌐 全局视图</n-button>
              <n-button size="tiny" secondary @click="reheatVisualGraph">重新布局</n-button>
              <n-button size="tiny" secondary @click="fitVisualGraph">适应画布</n-button>
              <n-button size="tiny" secondary @click="toggleVisualFullscreen">{{ isVisualFullscreen ? '退出全屏' : '⛶ 全屏' }}</n-button>
              <n-button size="tiny" type="primary" secondary :loading="visualLoading" @click="loadVisualGraph">刷新视图</n-button>
            </template>
            <n-button size="tiny" :type="visualPanelExpanded ? 'default' : 'primary'" @click="toggleVisualPanel">
              {{ visualPanelExpanded ? '收起画布' : '展开可视化图谱' }}
            </n-button>
          </n-space>
        </template>

        <div v-if="!visualPanelExpanded" style="padding: 6px 0;">
          <n-text depth="3" style="font-size: 12px;">
            为减少页面初始化资源占用，可视化关系图谱默认折叠且不请求图谱视图接口。点击右上角「展开可视化图谱」即可加载渲染。
          </n-text>
        </div>

        <n-space v-if="visualPanelExpanded" vertical :size="10">
          <!-- 过滤控制栏 -->
          <div style="display: flex; flex-wrap: wrap; align-items: center; gap: 8px;">
            <n-select
              v-model:value="visualDocFilter"
              :options="visualDocOptions"
              placeholder="按文档过滤（全部核心网络）"
              clearable
              filterable
              size="small"
              style="flex: 1 1 200px; min-width: 170px;"
            />
            <n-input
              v-model:value="visualPathPrefix"
              size="small"
              clearable
              placeholder="路径/目录过滤 (如 三联版)"
              style="flex: 1 1 170px; min-width: 150px;"
              @keyup.enter="loadVisualGraph"
            />
            <n-select
              v-model:value="visualMaxNodes"
              :options="visualMaxNodesOptions"
              size="small"
              style="width: 112px; flex-shrink: 0;"
            />
            <n-select
              v-model:value="visualEngine"
              :options="visualEngineOptions"
              size="small"
              style="width: 132px; flex-shrink: 0;"
            />
            <n-select
              v-model:value="visualSizingMode"
              :options="visualSizingOptions"
              size="small"
              style="width: 112px; flex-shrink: 0;"
            />
            <n-space align="center" :size="10" style="flex-shrink: 0;">
              <n-checkbox v-model:checked="visualIncludeHeadings" size="small">显示章节</n-checkbox>
              <n-checkbox v-model:checked="visualIncludeOrphans" size="small">孤立节点</n-checkbox>
              <n-button v-if="visualFocusMode === 'isolate'" size="tiny" type="warning" secondary @click="exitIsolateMode">退出关联隔离</n-button>
            </n-space>
          </div>

          <!-- 画布容器（支持全屏展开；由 createGraphRenderer 挂载 WebGL GPU 或 Canvas2D 画布） -->
          <div
            :style="isVisualFullscreen
              ? { position: 'fixed', inset: '14px', zIndex: 2050, borderRadius: '10px', overflow: 'hidden', border: '1px solid rgba(255,255,255,0.18)', background: '#111216', boxShadow: '0 20px 50px rgba(0,0,0,0.65)' }
              : { position: 'relative', width: '100%', height: '480px', borderRadius: '8px', overflow: 'hidden', border: '1px solid rgba(128, 128, 128, 0.22)', background: '#111216' }"
          >
            <div ref="graphCanvasRef" style="position: relative; width: 100%; height: 100%;"></div>

            <!-- 全屏右上角快捷控制 -->
            <div v-if="isVisualFullscreen" style="position: absolute; right: 12px; top: 12px; display: flex; gap: 6px; z-index: 5;">
              <n-button v-if="visualDocFilter || visualPathPrefix" size="tiny" type="info" secondary @click="resetVisualFilters">🌐 全局视图</n-button>
              <n-button size="tiny" secondary @click="fitVisualGraph">适应画布</n-button>
              <n-button size="tiny" type="warning" @click="toggleVisualFullscreen">退出全屏</n-button>
            </div>

            <!-- 左上角可点击图例（点击切换显隐对应节点类型） -->
            <div style="position: absolute; left: 10px; top: 10px; display: flex; flex-wrap: wrap; gap: 8px; padding: 5px 10px; border-radius: 6px; background: rgba(17, 18, 22, 0.82); backdrop-filter: blur(4px); font-size: 11px; color: #cbd5e1;">
              <span
                v-for="item in [
                  { type: 'document', label: '文档', color: NODE_PALETTE.document },
                  { type: 'heading', label: '章节', color: NODE_PALETTE.heading },
                  { type: 'person', label: '人名', color: NODE_PALETTE.person },
                  { type: 'location', label: '地名', color: NODE_PALETTE.location },
                  { type: 'org', label: '机构', color: NODE_PALETTE.org },
                  { type: 'term', label: '术语', color: NODE_PALETTE.term },
                  { type: 'tag', label: '标签', color: NODE_PALETTE.tag }
                ]"
                :key="item.type"
                @click="toggleVisualNodeType(item.type)"
                :style="{ cursor: 'pointer', opacity: selectedNodeTypes.includes(item.type) ? 1 : 0.35, userSelect: 'none' }"
                title="点击切换显示/隐藏该类型"
              >
                <i :style="{ display: 'inline-block', width: '8px', height: '8px', borderRadius: '50%', background: item.color, marginRight: '4px' }"></i>{{ item.label }}
              </span>
            </div>

            <!-- 左下角悬停节点即时提示 -->
            <div
              v-if="hoveredVisualNode"
              style="position: absolute; left: 10px; bottom: 10px; padding: 4px 10px; border-radius: 6px; background: rgba(17, 18, 22, 0.86); border: 1px solid rgba(255, 255, 255, 0.12); color: #e2e8f0; font-size: 12px; pointer-events: none;"
            >
              <strong>{{ hoveredVisualNode.title }}</strong> · {{ nodeTypeMeta[hoveredVisualNode.type]?.label || hoveredVisualNode.type }} · 度数 {{ hoveredVisualNode.degree }} · 权重 {{ hoveredVisualNode.weight }}
            </div>

            <!-- 右下角选中节点浮层（支持折叠/关闭，避免遮挡画布） -->
            <div
              v-if="selectedVisualNode && visualNodeCardCollapsed"
              style="position: absolute; right: 10px; bottom: 10px; max-width: 260px; padding: 5px 10px; border-radius: 8px; background: rgba(24, 24, 30, 0.90); border: 1px solid rgba(255, 255, 255, 0.14); color: #f1f5f9; font-size: 12px; display: flex; align-items: center; gap: 6px;"
            >
              <n-ellipsis style="max-width: 150px; font-weight: 600;">{{ selectedVisualNode.title }}</n-ellipsis>
              <n-button size="tiny" secondary type="primary" @click="visualNodeCardCollapsed = false">展开</n-button>
              <n-button size="tiny" quaternary @click="selectedVisualNode = null" title="关闭">×</n-button>
            </div>
            <div
              v-else-if="selectedVisualNode"
              style="position: absolute; right: 10px; bottom: 10px; max-width: 310px; padding: 8px 12px; border-radius: 8px; background: rgba(24, 24, 30, 0.92); border: 1px solid rgba(255, 255, 255, 0.14); color: #f1f5f9; font-size: 12px;"
            >
              <div style="display: flex; align-items: flex-start; justify-content: space-between; gap: 8px; margin-bottom: 4px;">
                <div style="font-weight: 600; word-break: break-all; flex: 1;">{{ selectedVisualNode.title }}</div>
                <div style="display: flex; align-items: center; gap: 2px; flex-shrink: 0;">
                  <n-button size="tiny" quaternary @click="visualNodeCardCollapsed = true" title="折叠卡片">收起</n-button>
                  <n-button size="tiny" quaternary @click="selectedVisualNode = null" title="关闭">×</n-button>
                </div>
              </div>
              <div style="opacity: 0.78; margin-bottom: 8px;">类型: {{ nodeTypeMeta[selectedVisualNode.type]?.label || selectedVisualNode.type }} · 连接度: {{ selectedVisualNode.degree }} · 权重: {{ selectedVisualNode.weight }}</div>
              <n-space :size="6" wrap>
                <n-button
                  size="tiny"
                  :type="visualFocusMode !== 'isolate' ? 'default' : (visualFocusDepth === 1 ? 'info' : 'warning')"
                  secondary
                  @click="cycleVisualFocusMode(false)"
                  title="点击切换视图：全图 → 仅看1跳 → 2跳扩展"
                >
                  {{ visualFocusMode !== 'isolate' ? '当前: 全图' : (visualFocusDepth === 1 ? '当前: 1跳' : '当前: 2跳') }}
                </n-button>
                <n-dropdown
                  trigger="click"
                  size="small"
                  placement="top-start"
                  :options="neighborFocusOptions"
                  @select="(key) => { neighborFocusValue = key; }"
                >
                  <n-button
                    size="tiny"
                    :type="neighborFocusValue !== 'all' ? 'info' : 'default'"
                    secondary
                    title="聚焦过滤该实体关联的特定邻居类型（中心实体始终保留）"
                  >
                    {{ neighborFocusLabel }} ▾
                  </n-button>
                </n-dropdown>
                <n-button size="tiny" type="primary" secondary @click="openSelectedVisualNode">
                  {{ (selectedVisualNode.type === 'document' || selectedVisualNode.type === 'heading') ? '在阅读器中打开' : '遍历邻居' }}
                </n-button>
                <n-button v-if="selectedVisualNode.type === 'document'" size="tiny" secondary @click="() => { visualDocFilter = selectedVisualNode.id; }">
                  仅看此文档
                </n-button>
                <n-button v-if="selectedVisualNode.type !== 'document' && selectedVisualNode.type !== 'heading'" size="tiny" type="error" secondary @click="blockSelectedVisualNodeAsStopword">
                  屏蔽噪声词
                </n-button>
                <n-button size="tiny" quaternary @click="openNerCuration">
                  治理规则
                </n-button>
              </n-space>
            </div>

            <div v-if="visualStats.nodes === 0 && !visualLoading" style="position: absolute; inset: 0; display: flex; align-items: center; justify-content: center; pointer-events: none;">
              <n-text depth="3">暂无符合过滤条件的图谱节点</n-text>
            </div>
          </div>
        </n-space>
      </n-card>

      <n-card title="节点查找与遍历">
        <n-space vertical>
          <n-input-group>
            <n-input
              v-model:value="searchQuery"
              placeholder="按标题搜索节点…"
              clearable
              @keyup.enter="searchNodes"
            />
            <n-button type="primary" @click="searchNodes" :loading="searching">搜索</n-button>
          </n-input-group>

          <n-space vertical size="small">
            <div class="filter-row">
              <n-text depth="2" class="filter-label">节点类型</n-text>
              <n-checkbox-group v-model:value="selectedNodeTypes">
                <n-space wrap size="small">
                  <n-checkbox
                    v-for="option in nodeTypeOptions"
                    :key="option.value"
                    :value="option.value"
                  >
                    {{ option.label }}
                  </n-checkbox>
                </n-space>
              </n-checkbox-group>
            </div>
          </n-space>

          <n-list v-if="filteredSearchResults.length" bordered>
            <n-list-item v-for="node in filteredSearchResults" :key="node.id">
              <n-space justify="space-between" align="center" style="width: 100%">
                <div class="graph-node-summary">
                  <n-space align="center" size="small" wrap>
                    <n-text strong>{{ node.title || getShortNodeId(node.id) }}</n-text>
                    <n-tag size="small" :type="nodeTypeMeta[node.type]?.tagType ?? 'default'">
                      {{ nodeTypeMeta[node.type]?.label ?? node.type }}
                    </n-tag>
                  </n-space>
                  <n-text depth="3" class="graph-node-id" :title="node.id">
                    {{ getShortNodeId(node.id) }}
                  </n-text>
                </div>
                <n-space size="small">
                  <n-button size="small" secondary @click="loadNeighbors(node.id)">遍历邻居</n-button>
                  <n-popconfirm @positive-click="handleDeleteNode(node.id)">
                    <template #trigger>
                      <n-button size="small" quaternary type="error">删除实体</n-button>
                    </template>
                    确定要删除该实体节点及其所有关联边吗？
                  </n-popconfirm>
                </n-space>
              </n-space>
            </n-list-item>
          </n-list>

          <n-empty
            v-else-if="searchResults.length && !filteredSearchResults.length"
            description="当前筛选条件下没有搜索结果"
          />

          <n-divider>或直接输入节点 ID</n-divider>
          <n-input-group>
            <n-input
              v-model:value="nodeId"
              placeholder="节点 ID（如 Projects/foo.md）"
              clearable
            />
            <n-input-number
              v-model:value="depth"
              :min="1"
              :max="3"
              style="width: 80px"
              placeholder="深度"
            />
            <n-button type="primary" @click="loadNeighbors(nodeId)" :loading="traversing">遍历</n-button>
          </n-input-group>
        </n-space>
      </n-card>

      <n-card
        v-if="traversalResult"
        :title="\`遍历结果 - 根节点: \${getShortNodeId(traversalResult.rootId)}\`"
      >
        <n-space vertical size="small" style="margin-bottom: 12px">
          <n-text depth="3" class="graph-node-id" :title="traversalResult.rootId">
            完整路径：{{ traversalResult.rootId }}
          </n-text>
          <div class="filter-row">
            <n-text depth="2" class="filter-label">节点类型</n-text>
            <n-checkbox-group v-model:value="selectedNodeTypes">
              <n-space wrap size="small">
                <n-checkbox
                  v-for="option in nodeTypeOptions"
                  :key="\`traversal-\${option.value}\`"
                  :value="option.value"
                >
                  {{ option.label }}
                </n-checkbox>
              </n-space>
            </n-checkbox-group>
          </div>
        </n-space>

        <n-tabs type="segment">
          <n-tab-pane name="nodes" :tab="\`节点 (\${filteredTraversalNodes.length}/\${traversalResult.nodes.length})\`">
            <n-data-table
              :columns="nodeColumns"
              :scroll-x="600"
              :data="filteredTraversalNodes"
              :pagination="{ pageSize: 20 }"
              size="small"
            />
          </n-tab-pane>

          <n-tab-pane name="edges" :tab="\`边 (\${traversalResult.edges.length})\`">
            <n-data-table
              :columns="edgeColumns"
              :scroll-x="560"
              :data="traversalResult.edges"
              :pagination="{ pageSize: 20 }"
              size="small"
            />
          </n-tab-pane>
        </n-tabs>
      </n-card>

      <n-empty v-else-if="!traversing && !searching" description="搜索节点或输入节点 ID 开始遍历知识图谱" />
    <!-- 手动干预模态框 -->
    <n-modal v-model:show="showAddModal" preset="card" title="知识图谱人工干预" style="max-width: min(520px, 95vw)">
      <n-tabs v-model:value="addTargetType" type="segment" style="margin-bottom: 16px">
        <n-tab-pane name="node" tab="新增/修正实体节点" />
        <n-tab-pane name="edge" tab="新增/修正关系边" />
      </n-tabs>

      <n-form v-if="addTargetType === 'node'" label-placement="left" label-width="90">
        <n-form-item label="实体 ID" required>
          <n-input v-model:value="newNodeForm.id" placeholder="例如 entity_qiaofeng 或 路径" />
        </n-form-item>
        <n-form-item label="实体标题" required>
          <n-input v-model:value="newNodeForm.title" placeholder="例如 乔峰" />
        </n-form-item>
        <n-form-item label="实体类别">
          <n-input v-model:value="newNodeForm.type" placeholder="例如 person, sect, document, concept" />
        </n-form-item>
        <n-space justify="end" style="margin-top: 12px">
          <n-button @click="showAddModal = false">取消</n-button>
          <n-button type="primary" :loading="savingGraphItem" @click="handleCreateNode">保存实体</n-button>
        </n-space>
      </n-form>

      <n-form v-else label-placement="left" label-width="90">
        <n-form-item label="源实体 ID" required>
          <n-input v-model:value="newEdgeForm.fromId" placeholder="例如 entity_qiaofeng" />
        </n-form-item>
        <n-form-item label="目标实体 ID" required>
          <n-input v-model:value="newEdgeForm.toId" placeholder="例如 entity_gaibang" />
        </n-form-item>
        <n-form-item label="关系类型" required>
          <n-input v-model:value="newEdgeForm.type" placeholder="例如 leader_of, friend_of, wikilink" />
        </n-form-item>
        <n-space justify="end" style="margin-top: 12px">
          <n-button @click="showAddModal = false">取消</n-button>
          <n-button type="primary" :loading="savingGraphItem" @click="handleCreateEdge">保存关系边</n-button>
        </n-space>
      </n-form>
    </n-modal>
  </n-space>
</div>
`;

component.__scopeId = "data-v-6f979cfa";
export default component;
