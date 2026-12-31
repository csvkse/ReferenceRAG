import { defineComponent as _defineComponent } from 'vue';
import { ref, onMounted, onUnmounted, onActivated, onDeactivated, h, computed, nextTick } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import { NTag, NButton, useMessage, useDialog } from 'naive-ui';
import { BookOutline, CubeOutline, FolderOutline, GridOutline, LayersOutline, PlayOutline, TrashOutline, RefreshOutline, AddOutline, SearchOutline, SettingsOutline, CreateOutline, DocumentTextOutline, CheckmarkCircleOutline } from '@vicons/ionicons5';
import { knowledgeBasesApi, sourcesApi, modelsApi } from '/app/api/index.js';
import { isDesktop, selectFolder } from '/core/platform.js';
import { useBreakpoints } from '/core/responsive.js';
import { JobCenter } from '/core/jobs/JobCenter.js';
import { useAsyncJob } from '/core/jobs/useAsyncJob.js';
import { createReindexDrawerMachine } from '/core/jobs/ReindexDrawerMachine.js';
import { normalizeReindexJob, toReindexShape, isTerminalStatus } from '/core/jobs/reindex-model.js';
import { normalizeChunkingSpec, formatChunkingSpecOptionLabel, formatChunkingSpecSummary, findChunkingSpec } from '/shared/chunking-spec.js';
import FolderPickerModal from '/app/components/FolderPickerModal.js';
import FolderReconciliationModal from '/app/components/FolderReconciliationModal.js';

const component = /*@__PURE__*/ _defineComponent({
    ...{ name: 'KnowledgeBases' },
    components: { FolderPickerModal, FolderReconciliationModal },
    __name: 'KnowledgeBases',
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const route = useRoute();
        const message = useMessage();
        const dialog = useDialog();
        const { isMobile } = useBreakpoints();

        // 双向关联定位：从源管理跳转过来时自动打开对应 KB 的连接器抽屉并高亮目标连接器
        const focusConnectorId = ref('');
        const sourceOrigins = ref({});
        const normalizePath = (p) => (p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
        const isFocusedConnector = (conn) => Boolean(focusConnectorId.value) && conn?.id === focusConnectorId.value;
        const getConnectorOrigin = (conn) =>
            sourceOrigins.value[normalizePath(conn?.targetPath)] ? '源文件管理' : '仅知识库';
        const viewInSourceManagement = (conn) => {
            router.push({ path: '/sources', query: { path: conn.targetPath } });
        };

        // 状态列表
        const loading = ref(false);
        const knowledgeBases = ref([]);
        const connectorsMap = ref({});
        const embeddingSpecs = ref([]);

        // 新建向导模态框状态
        const showCreateModal = ref(false);
        const creating = ref(false);
        const fetchingModels = ref(false);
        const probingDimension = ref(false);
        const remoteModelOptions = ref([]);

        // 独立分段规格与配置偏离诊断状态
        const chunkingSpecs = ref([]);
        const driftMap = ref({});
        const showSwitchModelModal = ref(false);
        const switchModelTargetKb = ref(null);
        const selectedTargetSpecId = ref('');
        const unbinding = ref(false);

        // ==================== 重构索引作业进度抽屉（显式 FSM + JobCenter 推送，P1-3/5） ====================
        const showReindexDrawer = ref(false);
        const reindexKb = ref(null);
        const reindexGenerationMap = ref({});   // kbId -> generation（回滚资格，一次性拉取，非轮询）
        const reindexSpeed = ref(0);
        const reindexEtaText = ref('估算中…');
        let reindexLastProcessed = 0;
        let reindexLastTickAt = 0;
        let reindexUnsubscribe = null;
        let unbindKbRefresh = null;

        const machine = createReindexDrawerMachine();
        const reindexKbKey = computed(() => reindexKb.value ? `kb:${reindexKb.value.id}` : 'global');
        // useAsyncJob 承载乐观入队（runJob：registerStartedJob → replaceJobId → 失败清理）
        const reindexAsyncJob = useAsyncJob(reindexKbKey, { defaultJobType: 'Reindex' });

        // 模板绑定全部由 FSM 派生（消灭四布尔耦合）
        const reindexJob = machine.job;
        const reindexGeneration = machine.generation;
        const reindexActive = machine.isActive;
        const reindexStatusLabel = machine.statusText;
        const reindexPhaseLabel = machine.phaseText;
        const reindexPercent = machine.percent;
        const reindexProgressStatus = machine.progressStatus;
        const reindexPhaseSteps = machine.phaseSteps;
        const reindexCancelling = machine.cancelling;
        const reindexRollingBack = machine.rollingBack;
        const reindexing = machine.enqueuing;
        const canCancel = machine.canCancel;
        const canRollback = machine.canRollback;
        const reindexSpeedText = computed(() => reindexSpeed.value > 0 ? `${reindexSpeed.value.toFixed(1)} 切片/秒` : '—');

        const updateReindexMetrics = (job) => {
            const now = Date.now();
            if (reindexLastTickAt > 0 && job.processedUnits > reindexLastProcessed) {
                const dt = (now - reindexLastTickAt) / 1000;
                if (dt > 0.2) {
                    const inst = (job.processedUnits - reindexLastProcessed) / dt;
                    reindexSpeed.value = reindexSpeed.value > 0 ? reindexSpeed.value * 0.7 + inst * 0.3 : inst;
                }
            }
            reindexLastProcessed = job.processedUnits;
            reindexLastTickAt = now;
            if (job.status === 'Succeeded') {
                reindexEtaText.value = '已完成';
            } else if (reindexSpeed.value > 0 && job.totalUnits > job.processedUnits) {
                const secs = Math.round((job.totalUnits - job.processedUnits) / reindexSpeed.value);
                reindexEtaText.value = secs >= 3600 ? `约 ${(secs / 3600).toFixed(1)} 小时`
                    : secs >= 60 ? `约 ${Math.ceil(secs / 60)} 分钟` : `约 ${secs} 秒`;
            } else {
                reindexEtaText.value = '估算中…';
            }
        };

        // 一次性拉取代次信息（回滚资格 + 续看种子），非轮询
        const loadGeneration = async (kbId) => {
            try {
                const res = await knowledgeBasesApi.getReindexStatus(kbId);
                const generation = res.data?.generation || null;
                machine.setGeneration(generation);
                reindexGenerationMap.value = { ...reindexGenerationMap.value, [kbId]: generation };
                const activeJob = res.data?.activeJob ? toReindexShape(normalizeReindexJob(res.data.activeJob)) : null;
                return { generation, activeJob };
            } catch (e) {
                return { generation: null, activeJob: null };
            }
        };

        const handleTerminal = (shape) => {
            const r = machine.send('TERMINAL', { job: shape });
            if (!r.ok) return;   // 已终态/非法 → 不重复 toast
            if (shape.status === 'Succeeded') {
                message.success(`重构完成：${shape.processedUnits} 个切片向量已原子切换至新代次`);
                reindexEtaText.value = '已完成';
            } else if (shape.status === 'PartiallySucceeded') {
                message.warning(`重构部分完成：${shape.processedUnits}/${shape.totalUnits} 个切片成功`);
            } else if (shape.status === 'Failed') {
                message.error('重构失败: ' + (shape.errorMessage || '未知错误'));
            } else if (shape.status === 'Cancelled') {
                message.warning('重构作业已取消，影子表已清理');
            }
            // 终态后拉取代次以启用回滚（knowledge_bases 列表刷新由 JobCenter 失效标签自动触发）
            if (reindexKb.value) loadGeneration(reindexKb.value.id);
        };

        const unsubscribeReindex = () => {
            if (reindexUnsubscribe) { reindexUnsubscribe(); reindexUnsubscribe = null; }
        };

        const subscribeReindex = (kbKey) => {
            unsubscribeReindex();
            reindexUnsubscribe = JobCenter.subscribeJob(kbKey, {
                onProgress: (u) => {
                    const shape = toReindexShape(u);
                    if (isTerminalStatus(shape.status)) { handleTerminal(shape); return; }
                    const st = machine.state.value;
                    if (st === 'active' || st === 'cancelling' || st === 'enqueuing') {
                        machine.send('PROGRESS', { job: shape });
                        updateReindexMetrics(shape);
                    }
                },
                onCompleted: (u) => handleTerminal(toReindexShape(u)),
                onFailed: (u) => handleTerminal(toReindexShape(u))
            });
        };

        const openReindexDrawer = async (kb, job = null) => {
            reindexKb.value = kb;
            reindexSpeed.value = 0;
            reindexEtaText.value = '估算中…';
            reindexLastProcessed = 0;
            reindexLastTickAt = 0;
            showReindexDrawer.value = true;
            machine.reset();
            subscribeReindex(`kb:${kb.id}`);
            const { generation, activeJob } = await loadGeneration(kb.id);
            // await 后读取实时作业，避免拉取代次期间作业终态导致的水合陈旧
            const live = JobCenter.getExactJob(`kb:${kb.id}`);
            const shape = live ? toReindexShape(live)
                : (job ? toReindexShape(normalizeReindexJob(job)) : activeJob);
            machine.hydrate(shape, generation);
            if (shape) updateReindexMetrics(shape);
        };

        // 关抽屉不停作业：保持 FSM 状态，仅暂停本抽屉观测（作业仍在 JobCenter/后端运行）
        const onReindexDrawerClosed = () => {
            machine.send('CLOSE');
            unsubscribeReindex();
        };

        const handleCancelReindex = () => {
            const job = machine.carrier.job;
            if (!job?.id) return;
            dialog.warning({
                title: '确认取消重构作业？',
                content: '取消后将清理影子表，本次已编码的向量不会保留；旧代索引不受影响，可随时重新触发重构。',
                positiveText: '确认取消',
                negativeText: '继续执行',
                onPositiveClick: async () => {
                    machine.send('CANCEL', { job });
                    try {
                        await knowledgeBasesApi.cancelJob(job.id);
                        machine.send('CANCEL_ACK');
                        message.info('已发送取消请求，等待作业安全停止…');
                    } catch (err) {
                        if (err.response?.status === 404) {
                            // 作业已结束（G-d 修复）：拉取终态快照，info 而非 error
                            let snapshot = job;
                            try {
                                const jr = await knowledgeBasesApi.getJob(job.id);
                                snapshot = toReindexShape(normalizeReindexJob(jr.data));
                            } catch (e) { /* 快照拉取失败则沿用当前 job */ }
                            machine.send('CANCEL_404', { job: snapshot });
                            message.info('作业已结束');
                        } else {
                            machine.send('CANCEL_FAIL');
                            message.error('取消失败: ' + (err.response?.data?.message || err.message));
                        }
                    }
                }
            });
        };

        const handleRollbackReindex = () => {
            if (!reindexKb.value) return;
            const gen = machine.carrier.generation;
            dialog.warning({
                title: '回滚至上一代向量索引？',
                content: `将知识库「${reindexKb.value.name}」恢复为切换前的上一代向量索引（${gen?.previousSpecId || '上一规格'}），当前新代向量将被丢弃。词法索引与切片文本不受影响。`,
                positiveText: '确认回滚',
                negativeText: '取消',
                onPositiveClick: async () => {
                    const r = machine.send('ROLLBACK', { generation: gen });
                    if (!r.ok) { message.warning('当前不可回滚'); return; }
                    try {
                        await knowledgeBasesApi.rollbackReindex(reindexKb.value.id);
                        message.success('已回滚至上一代向量索引');
                        const { generation } = await loadGeneration(reindexKb.value.id);
                        machine.send('ROLLBACK_DONE', { generation });
                        await loadKnowledgeBases();
                    } catch (err) {
                        machine.send('ROLLBACK_FAIL');
                        message.error('回滚失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        // 卡片徽标：直接读 JobCenter 精确作业（无 global 兜底），推送驱动响应式
        const kbActiveJob = (kbId) => JobCenter.getExactJob(`kb:${kbId}`);
        const reindexBadgePercent = (kbId) => {
            const j = kbActiveJob(kbId);
            if (!j) return 0;
            return Math.min(99, Math.round(j.progressPercent ?? 0));
        };

        // 一次性拉取各库代次（回滚资格）；进行中徽标由 JobCenter 推送驱动，无需逐库轮询
        const refreshReindexGenerations = async () => {
            const map = {};
            await Promise.all(knowledgeBases.value.map(async (kb) => {
                try {
                    const res = await knowledgeBasesApi.getReindexStatus(kb.id);
                    map[kb.id] = res.data?.generation || null;
                } catch (e) {
                    map[kb.id] = null;
                }
            }));
            reindexGenerationMap.value = map;
        };

        const createForm = ref({
            name: '',
            description: '',
            bindingMode: 'default', // 'default' | 'local' | 'online'
            localSpecId: '',
            onlineSpecId: '',
            chunkingSpecId: 'spec_chunk_default',
            initialFolder: '',
            initialPattern: '*.md,*.txt,*.pdf'
        });

        const bindingModeOptions = [
            { label: '🌟 系统默认模板 (极速零配置)', value: 'default' },
            { label: '💻 本地已就绪模型 (Local ONNX)', value: 'local' },
            { label: '🌐 在线服务商模型 (Cloud Providers)', value: 'online' },
            { label: '⚡ 纯词法检索 (免模型/零显存)', value: 'lexical' }
        ];

        const chunkingSpecOptions = computed(() => {
            if (chunkingSpecs.value.length === 0) {
                return [
                    { label: '段落自然凝聚 (DiscourseParagraph) · 800 tokens / 重叠 0 / Level2', value: 'spec_chunk_lexical_paragraph' },
                    { label: '通用平衡 (Balanced) · 512 tokens / 重叠 50 / Level2', value: 'spec_chunk_default' },
                    { label: '代码优先·含重叠 (CodeFirst) · 1024 tokens / 重叠 80 / Level2', value: 'spec_chunk_code_first' },
                    { label: '高密度事实问答 (PrecisionDense) · 256 tokens / 重叠 30 / Level2', value: 'spec_chunk_precision_dense' },
                    { label: '紧凑滑动窗口 (SlidingWindow) · 400 tokens / 重叠 40 / Level2', value: 'spec_chunk_lexical_dense' },
                    { label: '长篇叙事自适应 (DeepNarrative) · 1500 tokens / 重叠 150 / Level2', value: 'spec_chunk_narrative' },
                    { label: '代码优先·无重叠 (CodeFirst) · 1200 tokens / 重叠 0 / Level2', value: 'spec_chunk_lexical_code' }
                ];
            }
            return chunkingSpecs.value.map(s => ({
                label: formatChunkingSpecOptionLabel(s),
                value: s.id || s.Id
            }));
        });

        const allEmbeddingModelOptions = computed(() => {
            const list = embeddingSpecs.value.map(s => ({
                label: `${s.modelName || s.ModelName || s.id} (${s.dimension || s.Dimension || 0}d - ${s.searchBackend || s.ingestionBackend || 'Local'})`,
                value: s.id
            }));
            if (!list.some(s => s.value === 'spec_lexical_only')) {
                list.unshift({
                    label: '⚡ 纯词法模式 (FTS5 BM25 - 解绑/免模型/0显存)',
                    value: 'spec_lexical_only'
                });
            }
            return list;
        });

        const specById = computed(() => {
            const map = {};
            for (const s of embeddingSpecs.value) {
                if (s?.id) map[s.id] = s;
            }
            return map;
        });

        // 卡片主标签必须呈现「模型名 (维度)」，内部规格 ID（尤其是自动固化的
        // spec_emb_<kbId> 快照）只在 tooltip 中出现——它属于实现细节，不是用户可读身份。
        const kbModelLabel = (kb) => {
            if (kb.embeddingSpecId === 'spec_lexical_only') return '纯词法 (FTS5 BM25)';
            const spec = specById.value[kb.embeddingSpecId];
            const name = spec?.modelName || spec?.ModelName;
            const dim = spec?.dimension || spec?.Dimension;
            if (!name) return kb.embeddingSpecId;
            return dim ? `${name} (${dim}d)` : name;
        };

        const kbModelHint = (kb) => {
            if (kb.embeddingSpecId === 'spec_lexical_only') return '免模型 / 零显存';
            const spec = specById.value[kb.embeddingSpecId];
            const base = `规格 ID：${kb.embeddingSpecId}`;
            return spec?.maxTokens || spec?.MaxTokens ? `${base} · 上限 ${spec.maxTokens || spec.MaxTokens} tokens` : base;
        };

        // 「系统默认模板」实际固化的是**全局当前模型**，而不是列表里的 'default-spec' 占位条目
        // （后者是固定示例值 bge-small-zh-v1.5/512d，与实际快照可能不一致）。
        // 权威来源是 /index/models/current，读取真实 ModelName + Dimension 以免误导用户。
        const currentGlobalModel = ref(null);
        const loadCurrentGlobalModel = async () => {
            try {
                const res = await modelsApi.getCurrent();
                const data = res.data || {};
                currentGlobalModel.value = {
                    name: data.name || data.Name || data.modelName || data.ModelName,
                    dim: data.dimension || data.Dimension
                };
            } catch (err) {
                console.warn('获取当前全局模型失败:', err);
                currentGlobalModel.value = null;
            }
        };

        const defaultTemplateModelLabel = computed(() => {
            const cur = currentGlobalModel.value;
            if (cur?.name) return `${cur.name}${cur.dim ? ` (${cur.dim}d)` : ''}`;
            const spec = specById.value['default-spec'];
            const name = spec?.modelName || spec?.ModelName;
            const dim = spec?.dimension || spec?.Dimension;
            return name ? `${name}${dim ? ` (${dim}d)` : ''}` : '当前全局默认嵌入模型';
        });

        const allChunkingSpecs = ref([]);
        const chunkingDefaults = ref({ defaultDenseSpecId: 'spec_chunk_default', defaultLexicalSpecId: 'spec_chunk_lexical_paragraph' });

        // 统一从规格库解析可读名称与完整参数摘要（兼容存量 spec_chunk_<kbId> 快照）。
        const chunkingSpecLabel = (kb) => {
            const id = kb.chunkingSpecId || 'spec_chunk_default';
            const spec = findChunkingSpec(allChunkingSpecs.value, id) || findChunkingSpec(chunkingSpecs.value, id);
            return spec?.displayName || id;
        };

        const chunkingSpecHint = (kb) => {
            const id = kb.chunkingSpecId || 'spec_chunk_default';
            const spec = findChunkingSpec(allChunkingSpecs.value, id) || findChunkingSpec(chunkingSpecs.value, id);
            return spec ? `${formatChunkingSpecSummary(spec)}（${id}）` : `规格 ID：${id}`;
        };

        const localSpecs = computed(() => {
            return embeddingSpecs.value.filter(s => s.id.startsWith('local_') || s.searchBackend === 'LocalOnnx');
        });
        const onlineSpecs = computed(() => {
            return embeddingSpecs.value.filter(s => s.id.startsWith('prov_') || s.ingestionBackend === 'OpenAiApi');
        });

        const goToModelManagement = (tab = 'embedding') => {
            showCreateModal.value = false;
            router.push(tab === 'providers' ? '/models?tab=providers' : '/models');
        };

        const resetCreateForm = () => {
            createForm.value = {
                name: '',
                description: '',
                bindingMode: 'default',
                localSpecId: localSpecs.value[0]?.id || '',
                onlineSpecId: onlineSpecs.value[0]?.id || '',
                chunkingSpecId: 'spec_chunk_default',
                initialFolder: '',
                initialPattern: '*.md,*.txt,*.pdf'
            };
        };

        // 连接器抽屉状态
        const showConnectorDrawer = ref(false);
        const currentKb = ref(null);
        const currentConnectors = ref([]);
        const loadingConnectors = ref(false);
        const newConnectorPath = ref('');
        const newConnectorPattern = ref('*.md,*.txt,*.pdf');

        // 文件夹选择器状态
        const showFolderPicker = ref(false);
        const folderPickerTarget = ref('connector'); // 'initial' | 'connector'

        const handleFolderSelected = (selectedPath) => {
            if (selectedPath) {
                if (folderPickerTarget.value === 'initial') {
                    createForm.value.initialFolder = selectedPath;
                } else {
                    newConnectorPath.value = selectedPath;
                }
            }
        };

        const selectInitialDirectory = async () => {
            folderPickerTarget.value = 'initial';
            if (isDesktop) {
                try {
                    const path = await selectFolder();
                    if (path) handleFolderSelected(path);
                } catch (error) {
                    message.error(error.message);
                }
            } else {
                showFolderPicker.value = true;
            }
        };

        const selectConnectorDirectory = async () => {
            folderPickerTarget.value = 'connector';
            if (isDesktop) {
                try {
                    const path = await selectFolder();
                    if (path) handleFolderSelected(path);
                } catch (error) {
                    message.error(error.message);
                }
            } else {
                showFolderPicker.value = true;
            }
        };

        // 加载所有知识库及连接器
        const loadKnowledgeBases = async () => {
            loading.value = true;
            try {
                const res = await knowledgeBasesApi.getAll();
                const list = res.data || [];
                knowledgeBases.value = list.map(k => ({
                    id: k.id || k.Id,
                    name: k.name || k.Name,
                    description: k.description || k.Description,
                    enabled: k.enabled !== undefined ? k.enabled : k.Enabled,
                    embeddingSpecId: k.embeddingSpecId || k.EmbeddingSpecId,
                    chunkingSpecId: k.chunkingSpecId || k.ChunkingSpecId || 'spec_chunk_default',
                    createdAt: k.createdAt || k.CreatedAt,
                    updatedAt: k.updatedAt || k.UpdatedAt
                }));

                // 异步探测各知识库的配置偏离健康状态
                knowledgeBases.value.forEach(async (kb) => {
                    try {
                        const driftRes = await knowledgeBasesApi.checkDrift(kb.id);
                        if (driftRes.data) {
                            driftMap.value[kb.id] = driftRes.data;
                        }
                    } catch {}
                });
                
                // 并发获取各库连接器信息
                const map = {};
                await Promise.all(knowledgeBases.value.map(async (kb) => {
                    try {
                        const connRes = await knowledgeBasesApi.getConnectors(kb.id);
                        const cList = connRes.data || [];
                        map[kb.id] = cList.map(c => ({
                            id: c.id || c.Id,
                            kind: c.kind || c.Kind,
                            targetPath: c.targetPath || c.TargetPath,
                            filePattern: c.filePattern || c.FilePattern,
                            syncState: c.syncState || c.SyncState
                        }));
                    } catch (e) {
                        map[kb.id] = [];
                    }
                }));
                connectorsMap.value = map;

                // 连接器「来源」标识：config.Sources 中存在同路径的行 => 源文件管理，否则仅知识库
                try {
                    const srcRes = await sourcesApi.getAll();
                    const origins = {};
                    for (const s of (srcRes.data || [])) {
                        if (!s.isConnector && s.type !== 'KnowledgeBaseConnector') {
                            origins[normalizePath(s.path)] = true;
                        }
                    }
                    sourceOrigins.value = origins;
                } catch (e) {
                    sourceOrigins.value = {};
                }
            } catch (err) {
                console.error('加载知识库失败:', err);
                message.error('加载知识库失败: ' + (err.response?.data?.message || err.message));
            } finally {
                loading.value = false;
            }
            await refreshReindexGenerations();
        };

        // 读取来源页带过来的定位参数：?kb=<id>&connector=<connectorId>&path=<path>
        const syncFromRoute = async () => {
            focusConnectorId.value = route.query?.connector ? String(route.query.connector) : '';
            const kbId = route.query?.kb ? String(route.query.kb) : '';
            if (!kbId) return;
            const kb = knowledgeBases.value.find(k => k.id === kbId);
            if (!kb) return;
            await openConnectorsDrawer(kb);
            if (!focusConnectorId.value) return;
            await nextTick();
            document.getElementById(`connector-${focusConnectorId.value}`)
                ?.scrollIntoView({ block: 'center' });
        };

        // 加载预设模型规范
        const loadEmbeddingSpecs = async () => {
            try {
                const res = await knowledgeBasesApi.getEmbeddingSpecs();
                embeddingSpecs.value = res.data || [];
                if (!createForm.value.localSpecId && localSpecs.value.length > 0) {
                    createForm.value.localSpecId = localSpecs.value[0].id;
                }
                if (!createForm.value.onlineSpecId && onlineSpecs.value.length > 0) {
                    createForm.value.onlineSpecId = onlineSpecs.value[0].id;
                }
            } catch (err) {
                console.warn('获取预设 EmbeddingSpecs 失败:', err);
            }
        };

        // 加载分段策略规范（含历史快照用于存量库详情展示，下拉列表默认过滤历史快照）
        const loadChunkingSpecs = async () => {
            try {
                const [specsRes, defaultsRes] = await Promise.all([
                    knowledgeBasesApi.getChunkingSpecs(true),
                    knowledgeBasesApi.getChunkingDefaults().catch(() => null)
                ]);
                const normalized = (specsRes.data || []).map(normalizeChunkingSpec).filter(Boolean);
                allChunkingSpecs.value = normalized;
                chunkingSpecs.value = normalized.filter(s => !s.isLegacySnapshot);
                if (defaultsRes?.data) {
                    chunkingDefaults.value = {
                        defaultDenseSpecId: defaultsRes.data.defaultDenseSpecId || defaultsRes.data.DefaultDenseSpecId || 'spec_chunk_default',
                        defaultLexicalSpecId: defaultsRes.data.defaultLexicalSpecId || defaultsRes.data.DefaultLexicalSpecId || 'spec_chunk_lexical_paragraph'
                    };
                }
            } catch (err) {
                console.warn('获取分段策略失败:', err);
            }
        };

        // 打开更换模型弹窗
        const openSwitchModelModal = (kb) => {
            switchModelTargetKb.value = kb;
            selectedTargetSpecId.value = kb.embeddingSpecId || embeddingSpecs.value[0]?.id || '';
            showSwitchModelModal.value = true;
        };

        // 提交触发零停机蓝绿影子重构（作业化：202 入队后立即打开进度抽屉，后台独立执行）
        const handleTriggerReindex = async () => {
            if (!switchModelTargetKb.value) return;
            if (!selectedTargetSpecId.value || selectedTargetSpecId.value === 'spec_lexical_only') {
                message.warning('请选择目标向量模型规格（降级纯词法请使用「解绑模型」）');
                return;
            }
            const targetKb = switchModelTargetKb.value;
            const kbKey = `kb:${targetKb.id}`;
            // 入队期间暂停抽屉观测，避免 runJob 乐观清理误触终态回调
            unsubscribeReindex();
            machine.send('ENQUEUE');
            try {
                const res = await reindexAsyncJob.runJob(
                    () => knowledgeBasesApi.reindex(targetKb.id, { targetEmbeddingSpecId: selectedTargetSpecId.value }),
                    { jobType: 'Reindex', targetResource: kbKey, message: '重构作业入队中…' }
                );
                showSwitchModelModal.value = false;
                message.success('重构作业已入队，后台独立执行（不受页面超时影响）');
                machine.send('ENQUEUED', { job: toReindexShape(normalizeReindexJob(res.data)) });
                await openReindexDrawer(targetKb, res.data);
            } catch (err) {
                if (err.response?.status === 409) {
                    machine.send('ENQUEUE_409');
                    message.warning(err.response?.data?.message || '该知识库已有进行中的重构作业');
                    showSwitchModelModal.value = false;
                    await openReindexDrawer(targetKb);
                } else {
                    machine.send('ENQUEUE_FAIL');
                    message.error('重构入队失败: ' + (err.response?.data?.message || err.message));
                }
            }
        };

        // 解绑向量模型降级为纯词法检索
        const handleUnbindModel = () => {
            if (!switchModelTargetKb.value) return;
            dialog.warning({
                title: '确认解绑向量模型？',
                content: `将知识库 [${switchModelTargetKb.value.name}] 降级为纯词法检索模式（FTS5 BM25）。解绑后不再占用向量显存，历史切片文本与词法索引保持完整可用。后续随时可重新绑定模型。`,
                positiveText: '确认解绑降级',
                negativeText: '取消',
                onPositiveClick: async () => {
                    unbinding.value = true;
                    try {
                        const res = await knowledgeBasesApi.unbindModel(switchModelTargetKb.value.id);
                        message.success(res.data?.message || '已成功解绑模型，知识库已切换为纯词法检索模式');
                        showSwitchModelModal.value = false;
                        await loadKnowledgeBases();
                    } catch (err) {
                        message.error('解绑模型失败: ' + (err.response?.data?.message || err.message));
                    } finally {
                        unbinding.value = false;
                    }
                }
            });
        };

        // 切换线上服务商快捷地址
        const handleProviderChange = (provider) => {
            createForm.value.onlineProvider = provider;
            if (provider === 'siliconflow') {
                createForm.value.onlineBaseUrl = 'https://api.siliconflow.cn/v1';
                createForm.value.onlineModelName = 'BAAI/bge-m3';
                createForm.value.detectedDimension = 1024;
            } else if (provider === 'ollama') {
                createForm.value.onlineBaseUrl = 'http://localhost:11434/v1';
                createForm.value.onlineModelName = 'bge-m3';
                createForm.value.detectedDimension = 1024;
            } else if (provider === 'openai') {
                createForm.value.onlineBaseUrl = 'https://api.openai.com/v1';
                createForm.value.onlineModelName = 'text-embedding-3-small';
                createForm.value.detectedDimension = 1536;
            } else if (provider === 'deepseek') {
                createForm.value.onlineBaseUrl = 'https://api.deepseek.com/v1';
                createForm.value.onlineModelName = 'deepseek-chat';
                createForm.value.detectedDimension = 1024;
            }
        };

        // 动态拉取远程模型列表
        const handleDiscoverRemoteModels = async () => {
            if (!createForm.value.onlineBaseUrl) {
                message.warning('请先填写 API 基础地址');
                return;
            }
            fetchingModels.value = true;
            try {
                const res = await modelsApi.discoverRemoteModels({
                    baseUrl: createForm.value.onlineBaseUrl,
                    apiKey: createForm.value.onlineApiKey
                });
                const list = res.data?.models || [];
                remoteModelOptions.value = list.map(m => ({ label: m, value: m }));
                message.success(`成功拉取到 ${list.length} 个远端模型`);
                if (list.length > 0 && !createForm.value.onlineModelName) {
                    createForm.value.onlineModelName = list[0];
                }
            } catch (err) {
                console.error('拉取远端模型列表失败:', err);
                message.error('拉取模型失败: ' + (err.response?.data?.error || err.message));
            } finally {
                fetchingModels.value = false;
            }
        };

        // 自动探测向量维度
        const handleProbeDimension = async () => {
            if (!createForm.value.onlineBaseUrl || !createForm.value.onlineModelName) {
                message.warning('请先指定 API 地址与模型名称');
                return;
            }
            probingDimension.value = true;
            try {
                const res = await modelsApi.probeDimension({
                    baseUrl: createForm.value.onlineBaseUrl,
                    modelName: createForm.value.onlineModelName,
                    apiKey: createForm.value.onlineApiKey
                });
                if (res.data?.success && res.data.dimension > 0) {
                    createForm.value.detectedDimension = res.data.dimension;
                    message.success(`探针测试成功！已精准测得向量维度为: ${res.data.dimension} 维`);
                } else {
                    message.warning('探针未返回有效维度');
                }
            } catch (err) {
                console.error('探测维度失败:', err);
                message.error('探测失败: ' + (err.response?.data?.error || err.message));
            } finally {
                probingDimension.value = false;
            }
        };

        // 提交新建知识库
        const handleCreateSubmit = async () => {
            if (!createForm.value.name.trim()) {
                message.warning('知识库名称不能为空');
                return;
            }

            creating.value = true;
            try {
                let payload = {
                    name: createForm.value.name.trim(),
                    description: createForm.value.description.trim()
                };

                if (createForm.value.bindingMode === 'lexical') {
                    payload.embeddingSpecId = 'spec_lexical_only';
                    payload.chunkingSpecId = createForm.value.chunkingSpecId || chunkingDefaults.value.defaultLexicalSpecId || 'spec_chunk_lexical_paragraph';
                } else if (createForm.value.bindingMode === 'local') {
                    if (!createForm.value.localSpecId) {
                        message.warning('请选择已就绪的本地模型');
                        creating.value = false;
                        return;
                    }
                    payload.embeddingSpecId = createForm.value.localSpecId;
                } else if (createForm.value.bindingMode === 'online') {
                    if (!createForm.value.onlineSpecId) {
                        message.warning('请选择在线服务商纳管模型');
                        creating.value = false;
                        return;
                    }
                    payload.embeddingSpecId = createForm.value.onlineSpecId;
                } else {
                    // 默认模板模式
                    payload.embeddingSpecId = 'default-spec';
                }

                // 注入独立分段策略规格（使用全局默认指派）
                payload.chunkingSpecId = payload.chunkingSpecId || createForm.value.chunkingSpecId || chunkingDefaults.value.defaultDenseSpecId || 'spec_chunk_default';

                const res = await knowledgeBasesApi.create(payload);
                const newKb = res.data;
                const kbId = newKb.id || newKb.Id;
                const kbName = newKb.name || newKb.Name;
                message.success(`知识库「${kbName}」创建成功`);

                // 若指定了初始本地文件夹，自动绑定连接器
                if (createForm.value.initialFolder.trim()) {
                    try {
                        await knowledgeBasesApi.addConnector(kbId, {
                            kind: 'Folder',
                            targetPath: createForm.value.initialFolder.trim(),
                            filePattern: createForm.value.initialPattern.trim() || null
                        });
                        message.info('初始数据目录已成功挂载为连接器');
                    } catch (connErr) {
                        console.warn('挂载初始连接器失败:', connErr);
                    }
                }

                showCreateModal.value = false;
                // 重置表单
                createForm.value.name = '';
                createForm.value.description = '';
                createForm.value.initialFolder = '';
                // 新建库会固化 spec_emb_<kbId> 快照；必须重拉规格表，
                // 否则卡片无法把该快照 ID 映射成「模型名 (维度)」而回退显示裸 ID。
                await Promise.all([loadKnowledgeBases(), loadEmbeddingSpecs()]);
            } catch (err) {
                console.error('创建知识库失败:', err);
                message.error('创建失败: ' + (err.response?.data?.message || err.message));
            } finally {
                creating.value = false;
            }
        };

        // 打开连接器抽屉
        const openConnectorsDrawer = async (kb) => {
            currentKb.value = kb;
            showConnectorDrawer.value = true;
            newConnectorPath.value = '';
            await loadCurrentConnectors();
        };

        const loadCurrentConnectors = async () => {
            if (!currentKb.value) return;
            loadingConnectors.value = true;
            try {
                const res = await knowledgeBasesApi.getConnectors(currentKb.value.id);
                currentConnectors.value = res.data || [];
            } catch (err) {
                message.error('加载连接器列表失败');
            } finally {
                loadingConnectors.value = false;
            }
        };

        // 添加连接器
        const handleAddConnector = async () => {
            if (!newConnectorPath.value.trim()) {
                message.warning('请输入目标文件夹路径');
                return;
            }
            try {
                await knowledgeBasesApi.addConnector(currentKb.value.id, {
                    kind: 'Folder',
                    targetPath: newConnectorPath.value.trim(),
                    filePattern: newConnectorPattern.value.trim() || null
                });
                message.success('已成功挂载连接器');
                newConnectorPath.value = '';
                await loadCurrentConnectors();
                await loadKnowledgeBases();
            } catch (err) {
                message.error('添加连接器失败: ' + (err.response?.data?.message || err.message));
            }
        };

        // 删除连接器 (支持级联物理清理)
        const handleDeleteConnector = (connector) => {
            const connId = typeof connector === 'object' ? connector.id : connector;
            const targetPath = typeof connector === 'object' ? connector.targetPath : connId;
            dialog.warning({
                title: '解挂连接器与级联物理清理',
                content: `确定解挂并移除连接器 [${targetPath}] 吗？系统将彻底清理该连接器同步的历史文件、切片与词法/向量索引，杜绝幽灵切片残留。`,
                positiveText: '级联物理清理',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        // 级联物理清理 (cascade = true)
                        await knowledgeBasesApi.deleteConnector(currentKb.value.id, connId, true);
                        message.success('连接器已解除挂载并完成级联数据清理');
                        await loadCurrentConnectors();
                        await loadKnowledgeBases();
                    } catch (err) {
                        message.error('删除连接器失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        // 触发单个同步作业
        const handleTriggerSync = async (kbId, connectorId) => {
            try {
                const res = await knowledgeBasesApi.triggerSync(kbId, connectorId);
                message.success('已触发异步同步任务: ' + res.data.id);
            } catch (err) {
                message.error('触发同步失败: ' + (err.response?.data?.message || err.message));
            }
        };

        const reconciliationTarget = ref(null);
        const openFolderReconciliation = (conn) => {
            reconciliationTarget.value = { kbId: currentKb.value.id, connectorId: conn.id, targetPath: conn.targetPath };
        };
        const onReconciliationSubmitted = (jobId) => {
            reconciliationTarget.value = null;
            message.success('已提交对账同步作业 ' + jobId);
        };
        const { getFolderReconciliation, applyFolderReconciliation } = knowledgeBasesApi;

        // 同步当前知识库的所有连接器
        const handleSyncAllConnectors = async () => {
            if (!currentKb.value || currentConnectors.value.length === 0) return;
            let successCount = 0;
            for (const conn of currentConnectors.value) {
                try {
                    await knowledgeBasesApi.triggerSync(currentKb.value.id, conn.id);
                    successCount++;
                } catch (e) {
                    console.error('Trigger sync failed for connector:', conn.id, e);
                }
            }
            message.success(`已触发 ${successCount} 个连接器的同步任务`);
        };

        const getReachabilityTagType = (conn) => {
            if (!conn) return 'default';
            const state = conn.reachability || (conn.isReachable ? 'Reachable' : (conn.isReachable === false ? 'Unreachable' : 'Unknown'));
            if (state === 'Reachable') return 'success';
            if (state === 'AccessDenied') return 'warning';
            if (state === 'Unreachable') return 'error';
            return 'default';
        };

        const getReachabilityText = (conn) => {
            if (!conn) return '? 状态未决';
            const state = conn.reachability || (conn.isReachable ? 'Reachable' : (conn.isReachable === false ? 'Unreachable' : 'Unknown'));
            if (state === 'Reachable') return '● 目录可达';
            if (state === 'AccessDenied') return '▲ 权限不足';
            if (state === 'Unreachable') return '▲ 目录不可达';
            return '? 状态未决';
        };

        // ==================== 知识库编辑与启停 ====================
        const showEditModal = ref(false);
        const updatingKb = ref(false);
        const editForm = ref({ id: '', name: '', description: '', enabled: true, embeddingSpecId: '', chunkingSpecId: 'spec_chunk_default' });

        const openEditModal = (kb) => {
            editForm.value = {
                id: kb.id,
                name: kb.name,
                description: kb.description || '',
                enabled: kb.enabled,
                embeddingSpecId: kb.embeddingSpecId,
                chunkingSpecId: kb.chunkingSpecId || 'spec_chunk_default'
            };
            showEditModal.value = true;
        };

        const handleUpdateKbSubmit = async () => {
            if (!editForm.value.name.trim()) {
                message.error('知识库名称不能为空');
                return;
            }
            updatingKb.value = true;
            try {
                await knowledgeBasesApi.update(editForm.value.id, {
                    name: editForm.value.name.trim(),
                    description: editForm.value.description?.trim(),
                    enabled: editForm.value.enabled,
                    embeddingSpecId: editForm.value.embeddingSpecId,
                    chunkingSpecId: editForm.value.chunkingSpecId
                });
                message.success('知识库已更新');
                showEditModal.value = false;
                await loadKnowledgeBases();
            } catch (err) {
                message.error('更新知识库失败: ' + (err.response?.data?.message || err.message));
            } finally {
                updatingKb.value = false;
            }
        };

        // ==================== 知识库重新分段 (Re-chunking) ====================
        const showRechunkModal = ref(false);
        const rechunkTargetKb = ref(null);
        const selectedRechunkSpecId = ref('');
        const rechunking = ref(false);

        const rechunkCurrentSpec = computed(() => {
            const id = rechunkTargetKb.value?.chunkingSpecId || 'spec_chunk_default';
            return findChunkingSpec(allChunkingSpecs.value, id) || findChunkingSpec(chunkingSpecs.value, id);
        });

        const rechunkTargetSpec = computed(() => {
            const id = selectedRechunkSpecId.value || 'spec_chunk_default';
            return findChunkingSpec(allChunkingSpecs.value, id) || findChunkingSpec(chunkingSpecs.value, id);
        });

        const openRechunkModal = (kb) => {
            rechunkTargetKb.value = kb;
            selectedRechunkSpecId.value = kb.chunkingSpecId || 'spec_chunk_default';
            showRechunkModal.value = true;
        };

        const handleTriggerRechunk = async () => {
            if (!rechunkTargetKb.value) return;
            rechunking.value = true;
            try {
                const res = await knowledgeBasesApi.rechunk(rechunkTargetKb.value.id, {
                    targetChunkingSpecId: selectedRechunkSpecId.value
                });
                message.success(res.data?.message || '已成功启动全库重新分段与索引！');
                showRechunkModal.value = false;
                await loadKnowledgeBases();
            } catch (err) {
                message.error('重新分段失败: ' + (err.response?.data?.message || err.message));
            } finally {
                rechunking.value = false;
            }
        };

        const handleToggleKb = async (kb, enabled) => {
            try {
                await knowledgeBasesApi.toggle(kb.id, enabled);
                message.success(enabled ? '知识库已启用' : '知识库已停用');
                kb.enabled = enabled;
            } catch (err) {
                message.error('切换知识库状态失败: ' + (err.response?.data?.message || err.message));
            }
        };

        // ==================== 连接器编辑 ====================
        const showEditConnectorModal = ref(false);
        const updatingConn = ref(false);
        const editConnForm = ref({ id: '', targetPath: '', filePattern: '', enabled: true });

        const openEditConnectorModal = (conn) => {
            editConnForm.value = {
                id: conn.id,
                targetPath: conn.targetPath,
                filePattern: conn.filePattern || '*.md,*.txt,*.pdf',
                enabled: conn.enabled
            };
            showEditConnectorModal.value = true;
        };

        const handleUpdateConnectorSubmit = async () => {
            if (!editConnForm.value.targetPath.trim()) {
                message.error('连接器目标路径不能为空');
                return;
            }
            updatingConn.value = true;
            try {
                await knowledgeBasesApi.updateConnector(currentKb.value.id, editConnForm.value.id, {
                    targetPath: editConnForm.value.targetPath.trim(),
                    filePattern: editConnForm.value.filePattern?.trim(),
                    enabled: editConnForm.value.enabled
                });
                message.success('连接器配置已更新');
                showEditConnectorModal.value = false;
                await loadCurrentConnectors();
            } catch (err) {
                message.error('更新连接器失败: ' + (err.response?.data?.message || err.message));
            } finally {
                updatingConn.value = false;
            }
        };

        // ==================== 文档与切片管理 (HITL Explorer) ====================
        const showExplorerDrawer = ref(false);
        const explorerTab = ref('chunks'); // 'documents' | 'chunks'
        const explorerKb = ref(null);

        // 文档状态
        const documents = ref([]);
        const loadingDocs = ref(false);
        const docSearch = ref('');
        const docPage = ref(1);
        const docPageSize = ref(20);
        const docTotal = ref(0);

        // 切片状态
        const chunks = ref([]);
        const loadingChunks = ref(false);
        const chunkSearch = ref('');
        const chunkDocFilter = ref(null);
        const chunkEnabledOnly = ref(false);
        const chunkPage = ref(1);
        const chunkPageSize = ref(20);
        const chunkTotal = ref(0);

        // 单切片编辑与添加
        const editingChunkId = ref(null);
        const editingChunkText = ref('');
        const recomputeEmbeddingImmediately = ref(true);
        const savingChunk = ref(false);

        const showAddChunkModal = ref(false);
        const addingChunk = ref(false);
        const newChunkForm = ref({ text: '', title: '' });

        const showAddDocModal = ref(false);
        const addingDoc = ref(false);
        const newDocForm = ref({ sourceKey: '', content: '' });

        const handleAddDoc = async () => {
            if (!newDocForm.value.sourceKey.trim()) {
                message.warning('请输入文档标识 (SourceKey) 或文件路径');
                return;
            }
            if (!newDocForm.value.content.trim()) {
                message.warning('请输入文档正文内容');
                return;
            }
            addingDoc.value = true;
            try {
                await knowledgeBasesApi.createDocument(explorerKb.value.id, {
                    sourceKey: newDocForm.value.sourceKey.trim(),
                    content: newDocForm.value.content.trim()
                });
                message.success('已录入单篇文档并自动切块建引');
                showAddDocModal.value = false;
                newDocForm.value = { sourceKey: '', content: '' };
                await Promise.all([loadExplorerDocuments(), loadExplorerChunks()]);
                await loadKnowledgeBases();
            } catch (err) {
                message.error('录入文档失败: ' + (err.response?.data?.message || err.message));
            } finally {
                addingDoc.value = false;
            }
        };

        const openExplorerDrawer = async (kb) => {
            explorerKb.value = kb;
            explorerTab.value = 'chunks';
            chunkDocFilter.value = null;
            chunkSearch.value = '';
            chunkPage.value = 1;
            docPage.value = 1;
            docSearch.value = '';
            lexicalStatus.value = null;
            showExplorerDrawer.value = true;
            await Promise.all([loadExplorerDocuments(), loadExplorerChunks(), loadLexicalStatus(kb.id)]);
        };

        const loadExplorerDocuments = async () => {
            if (!explorerKb.value) return;
            loadingDocs.value = true;
            try {
                const res = await knowledgeBasesApi.getDocuments(explorerKb.value.id, {
                    page: docPage.value,
                    pageSize: docPageSize.value,
                    search: docSearch.value || undefined
                });
                documents.value = res.data.items || [];
                docTotal.value = res.data.total || 0;
            } catch (err) {
                message.error('获取文档列表失败: ' + (err.response?.data?.message || err.message));
            } finally {
                loadingDocs.value = false;
            }
        };

        const loadExplorerChunks = async () => {
            if (!explorerKb.value) return;
            loadingChunks.value = true;
            try {
                const res = await knowledgeBasesApi.getChunks(explorerKb.value.id, {
                    documentId: chunkDocFilter.value || undefined,
                    page: chunkPage.value,
                    pageSize: chunkPageSize.value,
                    search: chunkSearch.value || undefined,
                    enabledOnly: chunkEnabledOnly.value ? true : undefined
                });
                chunks.value = res.data.items || [];
                chunkTotal.value = res.data.total || 0;
            } catch (err) {
                message.error('获取切片列表失败: ' + (err.response?.data?.message || err.message));
            } finally {
                loadingChunks.value = false;
            }
        };

        const filterChunksByDoc = (doc) => {
            chunkDocFilter.value = doc.id;
            explorerTab.value = 'chunks';
            chunkPage.value = 1;
            loadExplorerChunks();
        };

        const handleDeleteDoc = (doc) => {
            dialog.warning({
                title: '确认删除文档',
                content: `确定要删除文档「${doc.sourceKey}」吗？这将同时清理其关联的所有分块与向量。 `,
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await knowledgeBasesApi.deleteDocument(explorerKb.value.id, doc.id);
                        message.success('文档已删除');
                        await loadExplorerDocuments();
                        if (chunkDocFilter.value === doc.id) {
                            chunkDocFilter.value = null;
                        }
                        await loadExplorerChunks();
                    } catch (err) {
                        message.error('删除文档失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        const rechunkingDocId = ref(null);
        const ocrDocId = ref(null);
        const isOcrSupportedDoc = (sourceKey) => {
            if (!sourceKey) return false;
            const lower = sourceKey.toLowerCase();
            return lower.endsWith('.pdf') || lower.endsWith('.png') || lower.endsWith('.jpg') || lower.endsWith('.jpeg') || lower.endsWith('.webp') || lower.endsWith('.bmp');
        };
        const handleOcrDoc = (doc) => {
            dialog.info({
                title: '确认启动端侧 OCR 识别',
                content: `确定要对扫描文档「${doc.sourceKey}」启动端侧 OCR 识别吗？系统将逐页转录图像为 Markdown 文本，并重新生成切片与语义索引。`,
                positiveText: '开始识别',
                negativeText: '取消',
                onPositiveClick: async () => {
                    ocrDocId.value = doc.id;
                    try {
                        const res = await knowledgeBasesApi.ocrDocument(explorerKb.value.id, doc.id);
                        const info = res.data;
                        if (info.status === 'ScannedRequiresOcr') {
                            message.warning(info.message || '系统尚未装配 OCR 推理模型或多模态服务，暂无法执行图像识别');
                        } else if (info.status === 'ExtractionFailed') {
                            message.error(info.message || 'OCR 识别执行失败');
                        } else if (info.status === 'EmptyDocument') {
                            message.info(info.message || 'OCR 识别完毕，但图像中未识别出有效文本');
                        } else {
                            message.success(info.message || `OCR 识别与重新切片完成，生成 ${info.chunkCount} 个切片`);
                        }
                        await loadExplorerDocuments();
                        await loadExplorerChunks();
                    } catch (err) {
                        message.error('OCR 识别失败: ' + (err.response?.data?.message || err.response?.data?.error || err.message));
                    } finally {
                        ocrDocId.value = null;
                    }
                }
            });
        };
        const handleRechunkDoc = (doc) => {
            dialog.warning({
                title: '确认重新切片',
                content: `确定要对文档「${doc.sourceKey}」重新切片吗？系统将按照当前知识库配置重新解析并生成切片与向量，历史异常或乱码切片将被彻底覆盖清除。`,
                positiveText: '确认重新切片',
                negativeText: '取消',
                onPositiveClick: async () => {
                    rechunkingDocId.value = doc.id;
                    try {
                        const res = await knowledgeBasesApi.rechunkDocument(explorerKb.value.id, doc.id);
                        const info = res.data;
                        if (info.status === 'ScannedRequiresOcr') {
                            message.warning(info.message || '文档为扫描版或图片型PDF，无数字文本层，已安全跳过');
                        } else if (info.status === 'ExtractionFailed') {
                            message.error(info.message || '文档重新切片解析失败');
                        } else if (info.status === 'EmptyDocument') {
                            message.info(info.message || '文档内容为空');
                        } else if (info.status === 'QualityRejected') {
                            message.error(info.message || '切片未通过质量准入门禁');
                        } else {
                            message.success(info.message || `文档重新切片完成，生成 ${info.chunkCount} 个切片`);
                        }
                        await loadExplorerDocuments();
                        await loadExplorerChunks();
                    } catch (err) {
                        message.error('重新切片失败: ' + (err.response?.data?.message || err.response?.data?.error || err.message));
                    } finally {
                        rechunkingDocId.value = null;
                    }
                }
            });
        };

        const handleToggleChunk = async (chunk, enabled) => {
            try {
                await knowledgeBasesApi.toggleChunk(explorerKb.value.id, chunk.id, enabled);
                chunk.enabled = enabled;
                message.success(enabled ? '切片已启用' : '切片已停用');
            } catch (err) {
                message.error('切换切片状态失败: ' + (err.response?.data?.message || err.message));
            }
        };

        const startEditChunk = (chunk) => {
            editingChunkId.value = chunk.id;
            editingChunkText.value = chunk.text;
            recomputeEmbeddingImmediately.value = true;
        };

        const cancelEditChunk = () => {
            editingChunkId.value = null;
            editingChunkText.value = '';
        };

        const saveEditChunk = async (chunk) => {
            if (!editingChunkText.value.trim()) {
                message.error('切片文本不能为空');
                return;
            }
            savingChunk.value = true;
            try {
                const res = await knowledgeBasesApi.updateChunk(explorerKb.value.id, chunk.id, {
                    text: editingChunkText.value.trim(),
                    recomputeEmbeddingImmediately: recomputeEmbeddingImmediately.value
                });
                message.success('切片已更新并同步刷新全文索引与向量');
                chunk.text = res.data.text;
                chunk.tokenCount = res.data.tokenCount;
                chunk.hasVector = res.data.hasVector;
                editingChunkId.value = null;
            } catch (err) {
                message.error('保存切片失败: ' + (err.response?.data?.message || err.message));
            } finally {
                savingChunk.value = false;
            }
        };

        const handleDeleteChunk = (chunk) => {
            dialog.warning({
                title: '确认删除切片',
                content: '确定要删除该切片分段吗？此操作不可逆。',
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await knowledgeBasesApi.deleteChunk(explorerKb.value.id, chunk.id);
                        message.success('切片已删除');
                        await loadExplorerChunks();
                    } catch (err) {
                        message.error('删除切片失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        const handleAddChunk = async () => {
            if (!newChunkForm.value.text.trim()) {
                message.error('切片内容不能为空');
                return;
            }
            addingChunk.value = true;
            try {
                await knowledgeBasesApi.createChunk(explorerKb.value.id, {
                    text: newChunkForm.value.text.trim(),
                    documentId: chunkDocFilter.value || null
                });
                message.success('已成功添加切片');
                showAddChunkModal.value = false;
                newChunkForm.value = { text: '', title: '' };
                await loadExplorerChunks();
            } catch (err) {
                message.error('添加切片失败: ' + (err.response?.data?.message || err.message));
            } finally {
                addingChunk.value = false;
            }
        };

        // 删除知识库
        const handleDeleteKnowledgeBase = (kb) => {
            dialog.warning({
                title: '确认删除知识库',
                content: `确定要删除知识库「${kb.name}」吗？这将彻底清理其物理存储数据库(kb.db)与全部索引。`,
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await knowledgeBasesApi.delete(kb.id);
                        message.success(`知识库「${kb.name}」已安全删除`);
                        await loadKnowledgeBases();
                    } catch (err) {
                        message.error('删除知识库失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        // ==================== 规格库治理 (EmbeddingSpec / ChunkingSpec CRUD) ====================
        const showSpecsModal = ref(false);
        const specsTab = ref('embedding');
        const savingSpec = ref(false);
        const createEmptyEmbeddingSpecForm = () => ({
            id: '',
            modelName: '',
            dimension: 1024,
            metric: 'cosine',
            maxTokens: 512,
            queryPrefix: '',
            documentPrefix: '',
            enableDualChannel: false,
            ingestionBackend: '',
            ingestionBaseUrl: '',
            ingestionApiKey: '',
            searchBackend: '',
            isEdit: false
        });
        const createEmptyChunkingSpecForm = () => ({
            id: '',
            mode: 'Adaptive',
            strategyType: 'Balanced',
            adaptiveLevel: 'Level2',
            maxTokens: 512,
            minTokens: 50,
            overlapTokens: 50,
            targetWindowUtilizationPercent: 70,
            preserveCodeBlocks: true,
            preserveTables: true,
            preserveHeadings: true,
            isEdit: false
        });
        const embeddingSpecForm = ref(createEmptyEmbeddingSpecForm());
        const chunkingSpecForm = ref(createEmptyChunkingSpecForm());

        const openSpecsModal = async () => {
            showSpecsModal.value = true;
            await Promise.all([loadEmbeddingSpecs(), loadChunkingSpecs()]);
        };
        const resetEmbeddingSpecForm = () => { embeddingSpecForm.value = createEmptyEmbeddingSpecForm(); };
        const editEmbeddingSpec = (spec) => {
            embeddingSpecForm.value = {
                id: spec.id || '',
                modelName: spec.modelName || '',
                dimension: spec.dimension || 1024,
                metric: spec.metric || 'cosine',
                maxTokens: spec.maxTokens || 512,
                queryPrefix: spec.queryPrefix || '',
                documentPrefix: spec.documentPrefix || '',
                enableDualChannel: Boolean(spec.enableDualChannel),
                ingestionBackend: spec.ingestionBackend || '',
                ingestionBaseUrl: spec.ingestionBaseUrl || '',
                ingestionApiKey: spec.ingestionApiKey || '',
                searchBackend: spec.searchBackend || '',
                isEdit: true
            };
        };
        const handleSaveEmbeddingSpec = async () => {
            if (!embeddingSpecForm.value.modelName?.trim()) {
                message.warning('请填写模型标识 (ModelName)');
                return;
            }
            savingSpec.value = true;
            try {
                const f = embeddingSpecForm.value;
                const payload = {
                    id: f.id?.trim() || '',
                    modelName: f.modelName.trim(),
                    dimension: Number(f.dimension || 1024),
                    metric: f.metric || 'cosine',
                    queryPrefix: f.queryPrefix?.trim() || null,
                    documentPrefix: f.documentPrefix?.trim() || null,
                    maxTokens: Number(f.maxTokens || 512),
                    enableDualChannel: Boolean(f.enableDualChannel),
                    ingestionBackend: f.ingestionBackend?.trim() || null,
                    ingestionBaseUrl: f.ingestionBaseUrl?.trim() || null,
                    ingestionApiKey: f.ingestionApiKey?.trim() || null,
                    searchBackend: f.searchBackend?.trim() || null
                };
                if (f.isEdit && f.id) {
                    await knowledgeBasesApi.updateEmbeddingSpec(f.id, payload);
                    message.success(`嵌入规格 "${f.id}" 已更新`);
                } else {
                    await knowledgeBasesApi.createEmbeddingSpec(payload);
                    message.success('嵌入规格已创建');
                }
                resetEmbeddingSpecForm();
                await loadEmbeddingSpecs();
            } catch (err) {
                message.error('保存嵌入规格失败: ' + (err.response?.data?.message || err.message));
            } finally {
                savingSpec.value = false;
            }
        };
        const handleDeleteEmbeddingSpec = async (specId) => {
            try {
                await knowledgeBasesApi.deleteEmbeddingSpec(specId);
                message.success(`已删除嵌入规格 "${specId}"`);
                await loadEmbeddingSpecs();
            } catch (err) {
                message.error('删除嵌入规格失败: ' + (err.response?.data?.message || err.message));
            }
        };

        const resetChunkingSpecForm = () => { chunkingSpecForm.value = createEmptyChunkingSpecForm(); };
        const editChunkingSpec = (spec) => {
            chunkingSpecForm.value = {
                id: spec.id || '',
                mode: spec.mode || 'Adaptive',
                strategyType: spec.strategyType || 'Balanced',
                adaptiveLevel: spec.adaptiveLevel || 'Level2',
                maxTokens: spec.maxTokens ?? 512,
                minTokens: spec.minTokens ?? 50,
                overlapTokens: spec.overlapTokens ?? 50,
                targetWindowUtilizationPercent: spec.targetWindowUtilizationPercent ?? 70,
                preserveCodeBlocks: spec.preserveCodeBlocks !== false,
                preserveTables: spec.preserveTables !== false,
                preserveHeadings: spec.preserveHeadings !== false,
                isEdit: true
            };
        };
        const handleSaveChunkingSpec = async () => {
            if (!chunkingSpecForm.value.strategyType?.trim()) {
                message.warning('请填写策略类型 (StrategyType)');
                return;
            }
            savingSpec.value = true;
            try {
                const f = chunkingSpecForm.value;
                const payload = {
                    id: f.id?.trim() || '',
                    mode: f.mode || 'Adaptive',
                    strategyType: f.strategyType.trim(),
                    adaptiveLevel: f.adaptiveLevel || 'Level2',
                    maxTokens: Number(f.maxTokens || 512),
                    minTokens: Number(f.minTokens || 50),
                    overlapTokens: Number(f.overlapTokens ?? 50),
                    targetWindowUtilizationPercent: Number(f.targetWindowUtilizationPercent || 70),
                    preserveCodeBlocks: Boolean(f.preserveCodeBlocks),
                    preserveTables: Boolean(f.preserveTables),
                    preserveHeadings: Boolean(f.preserveHeadings)
                };
                if (f.isEdit && f.id) {
                    await knowledgeBasesApi.updateChunkingSpec(f.id, payload);
                    message.success(`分段规格 "${f.id}" 已更新`);
                } else {
                    await knowledgeBasesApi.createChunkingSpec(payload);
                    message.success('分段规格已创建');
                }
                resetChunkingSpecForm();
                await loadChunkingSpecs();
            } catch (err) {
                message.error('保存分段规格失败: ' + (err.response?.data?.message || err.message));
            } finally {
                savingSpec.value = false;
            }
        };
        const handleDeleteChunkingSpec = async (specId) => {
            try {
                await knowledgeBasesApi.deleteChunkingSpec(specId);
                message.success(`已删除分段规格 "${specId}"`);
                await loadChunkingSpecs();
            } catch (err) {
                message.error('删除分段规格失败: ' + (err.response?.data?.message || err.message));
            }
        };

        // ==================== 挂载漂移对账与关联事件审计 ====================
        const showAuditModal = ref(false);
        const auditLoading = ref(false);
        const reconciling = ref(false);
        const reconcileReport = ref(null);
        const linkEvents = ref([]);
        const rebindDrafts = ref({});

        const loadAuditData = async () => {
            auditLoading.value = true;
            try {
                const [repRes, evtRes] = await Promise.allSettled([
                    knowledgeBasesApi.getLatestReconcile(),
                    knowledgeBasesApi.getLinkEvents(50)
                ]);
                if (repRes.status === 'fulfilled') reconcileReport.value = repRes.value?.data || null;
                if (evtRes.status === 'fulfilled') linkEvents.value = evtRes.value?.data || [];
            } catch (err) {
                console.warn('获取对账与事件失败:', err);
            } finally {
                auditLoading.value = false;
            }
        };
        const openAuditModal = async () => {
            showAuditModal.value = true;
            await loadAuditData();
        };
        const runReconcileNow = async () => {
            reconciling.value = true;
            try {
                const res = await knowledgeBasesApi.reconcile();
                reconcileReport.value = res.data || null;
                const evtRes = await knowledgeBasesApi.getLinkEvents(50);
                linkEvents.value = evtRes.data || [];
                message.success('已完成挂载对账扫描');
            } catch (err) {
                message.error('执行对账失败: ' + (err.response?.data?.message || err.message));
            } finally {
                reconciling.value = false;
            }
        };
        const handleRebindIssue = async (issue, candidatePath = null) => {
            const targetPath = (candidatePath || rebindDrafts.value[issue.connectorId] || '').trim();
            if (!targetPath) {
                message.warning('请输入或选择要重绑的新目录路径');
                return;
            }
            try {
                await knowledgeBasesApi.rebindConnector({
                    knowledgeBaseId: issue.knowledgeBaseId,
                    connectorId: issue.connectorId,
                    targetPath
                });
                message.success('连接器重绑成功');
                await Promise.all([runReconcileNow(), loadKnowledgeBases()]);
            } catch (err) {
                message.error('重绑失败: ' + (err.response?.data?.message || err.message));
            }
        };
        const handleCleanupOrphanIssue = async (issue, purgeData = false) => {
            try {
                await knowledgeBasesApi.cleanupOrphan({
                    knowledgeBaseId: issue.knowledgeBaseId,
                    connectorId: issue.connectorId,
                    purgeData
                });
                message.success('已清理失效连接器');
                await Promise.all([runReconcileNow(), loadKnowledgeBases()]);
            } catch (err) {
                message.error('清理失败: ' + (err.response?.data?.message || err.message));
            }
        };

        // ==================== 知识库作业中心 & 历史清理 ====================
        const showKbJobsModal = ref(false);
        const kbJobsLoading = ref(false);
        const kbActiveJobs = ref([]);
        const kbHistoryJobs = ref([]);

        const loadKbJobsModal = async () => {
            kbJobsLoading.value = true;
            try {
                const [actRes, histRes] = await Promise.allSettled([
                    knowledgeBasesApi.getActiveJobs(),
                    knowledgeBasesApi.getJobHistory()
                ]);
                if (actRes.status === 'fulfilled') kbActiveJobs.value = actRes.value?.data || [];
                if (histRes.status === 'fulfilled') kbHistoryJobs.value = histRes.value?.data || [];
            } finally {
                kbJobsLoading.value = false;
            }
        };
        const openKbJobsModal = async () => {
            showKbJobsModal.value = true;
            await loadKbJobsModal();
        };
        const handleCancelKbJob = async (jobId) => {
            try {
                await knowledgeBasesApi.cancelJob(jobId);
                message.success('已发送取消指令');
                await loadKbJobsModal();
            } catch (err) {
                message.error('取消失败: ' + (err.response?.data?.message || err.message));
            }
        };
        const handleDeleteKbJob = async (jobId) => {
            try {
                await knowledgeBasesApi.deleteJob(jobId);
                message.success('作业记录已删除');
                await loadKbJobsModal();
            } catch (err) {
                message.error('删除失败: ' + (err.response?.data?.message || err.message));
            }
        };
        const handlePruneKbJobs = async (daysOlderThan = null) => {
            try {
                const params = daysOlderThan != null ? { daysOlderThan } : {};
                const res = await knowledgeBasesApi.pruneJobs(params);
                message.success(`已清理 ${res.data?.prunedCount ?? 0} 条历史作业记录`);
                await loadKbJobsModal();
            } catch (err) {
                message.error('清理作业历史失败: ' + (err.response?.data?.message || err.message));
            }
        };

        // ==================== Explorer 词法倒排索引诊断与修复 ====================
        const lexicalStatus = ref(null);
        const lexicalLoading = ref(false);
        const lexicalMutating = ref(false);

        const loadLexicalStatus = async (kbId = explorerKb.value?.id) => {
            if (!kbId) return;
            lexicalLoading.value = true;
            try {
                const res = await knowledgeBasesApi.getLexicalIndexStatus(kbId);
                lexicalStatus.value = res.data || null;
            } catch (err) {
                console.warn('获取词法倒排状态失败:', err);
            } finally {
                lexicalLoading.value = false;
            }
        };
        const handleBackfillLexical = async (rebuild = false) => {
            if (!explorerKb.value) return;
            lexicalMutating.value = true;
            try {
                await knowledgeBasesApi.backfillLexicalIndex(explorerKb.value.id, { batchSize: 500, rebuild });
                message.success(rebuild ? '词法索引已全量重建' : '词法索引增量补齐完成');
                await loadLexicalStatus(explorerKb.value.id);
            } catch (err) {
                message.error('词法索引补齐失败: ' + (err.response?.data?.message || err.message));
            } finally {
                lexicalMutating.value = false;
            }
        };
        const handleRepairLexical = async () => {
            if (!explorerKb.value) return;
            lexicalMutating.value = true;
            try {
                const res = await knowledgeBasesApi.repairLexicalIndex(explorerKb.value.id);
                message.success(`修复完成：清理重复行 ${res.data?.removedRows ?? 0} 条`);
                await loadLexicalStatus(explorerKb.value.id);
            } catch (err) {
                message.error('词法索引修复失败: ' + (err.response?.data?.message || err.message));
            } finally {
                lexicalMutating.value = false;
            }
        };

        onMounted(async () => {
            await JobCenter.initialize();
            unbindKbRefresh = JobCenter.registerRefresher('knowledge_bases', () => loadKnowledgeBases());
            await Promise.all([loadKnowledgeBases(), loadEmbeddingSpecs(), loadChunkingSpecs(), loadCurrentGlobalModel()]);
            await syncFromRoute();
        });

        onActivated(async () => {
            if (reindexKb.value && showReindexDrawer.value) subscribeReindex(`kb:${reindexKb.value.id}`);
            await Promise.all([loadKnowledgeBases(), loadEmbeddingSpecs(), loadChunkingSpecs(), loadCurrentGlobalModel()]);
            await syncFromRoute();
        });

        // keep-alive 失活：暂停本抽屉观测（JobCenter 全局推送/心跳不受影响）
        onDeactivated(() => { unsubscribeReindex(); });

        onUnmounted(() => {
            unsubscribeReindex();
            if (unbindKbRefresh) { unbindKbRefresh(); unbindKbRefresh = null; }
        });

        const __returned__ = {
            isMobile,
            route, focusConnectorId, isFocusedConnector, getConnectorOrigin, viewInSourceManagement, syncFromRoute,
            chunkingSpecs, chunkingSpecOptions, driftMap, showSwitchModelModal, switchModelTargetKb, selectedTargetSpecId,
            reindexing, unbinding, openSwitchModelModal, handleTriggerReindex, handleUnbindModel, allEmbeddingModelOptions, loadChunkingSpecs,
            showReindexDrawer, reindexKb, reindexJob, reindexGeneration, reindexCancelling, reindexRollingBack,
            reindexGenerationMap, reindexSpeed, reindexSpeedText, reindexEtaText, reindexActive, reindexStatusLabel,
            reindexPhaseLabel, reindexPercent, reindexProgressStatus, reindexPhaseSteps, reindexBadgePercent,
            canCancel, canRollback, kbActiveJob,
            openReindexDrawer, onReindexDrawerClosed, handleCancelReindex, handleRollbackReindex, refreshReindexGenerations,
            showRechunkModal, rechunkTargetKb, selectedRechunkSpecId, rechunking, openRechunkModal, handleTriggerRechunk,
            showEditModal, updatingKb, editForm, openEditModal, handleUpdateKbSubmit, handleToggleKb,
            showEditConnectorModal, updatingConn, editConnForm, openEditConnectorModal, handleUpdateConnectorSubmit,
            showExplorerDrawer, explorerTab, explorerKb, openExplorerDrawer,
            documents, loadingDocs, docSearch, docPage, docPageSize, docTotal, loadExplorerDocuments, filterChunksByDoc, handleDeleteDoc,
            chunks, loadingChunks, chunkSearch, chunkDocFilter, chunkEnabledOnly, chunkPage, chunkPageSize, chunkTotal, loadExplorerChunks,
            editingChunkId, editingChunkText, recomputeEmbeddingImmediately, savingChunk, startEditChunk, cancelEditChunk, saveEditChunk,
            handleToggleChunk, handleDeleteChunk, showAddChunkModal, addingChunk, newChunkForm, handleAddChunk, showAddDocModal, addingDoc, newDocForm, handleAddDoc,
            showSpecsModal, specsTab, savingSpec, embeddingSpecForm, chunkingSpecForm, openSpecsModal, resetEmbeddingSpecForm, editEmbeddingSpec, handleSaveEmbeddingSpec, handleDeleteEmbeddingSpec, resetChunkingSpecForm, editChunkingSpec, handleSaveChunkingSpec, handleDeleteChunkingSpec,
            showAuditModal, auditLoading, reconciling, reconcileReport, linkEvents, rebindDrafts, openAuditModal, runReconcileNow, handleRebindIssue, handleCleanupOrphanIssue,
            showKbJobsModal, kbJobsLoading, kbActiveJobs, kbHistoryJobs, openKbJobsModal, loadKbJobsModal, handleCancelKbJob, handleDeleteKbJob, handlePruneKbJobs,
            lexicalStatus, lexicalLoading, lexicalMutating, loadLexicalStatus, handleBackfillLexical, handleRepairLexical,
            get CreateOutline() { return CreateOutline; },
            get DocumentTextOutline() { return DocumentTextOutline; },
            get CheckmarkCircleOutline() { return CheckmarkCircleOutline; },
            

            router, message, dialog, loading, knowledgeBases, connectorsMap, embeddingSpecs, localSpecs, onlineSpecs, goToModelManagement, resetCreateForm,
            rechunkingDocId, handleRechunkDoc,
            ocrDocId, handleOcrDoc, isOcrSupportedDoc,
            bindingModeOptions, specById, kbModelLabel, kbModelHint, defaultTemplateModelLabel,
            chunkingSpecLabel, chunkingSpecHint, currentGlobalModel, loadCurrentGlobalModel,
            rechunkCurrentSpec, rechunkTargetSpec, formatChunkingSpecSummary, chunkingDefaults,
            showCreateModal, creating, fetchingModels, probingDimension, remoteModelOptions, createForm,
            showConnectorDrawer, currentKb, currentConnectors, loadingConnectors, newConnectorPath, newConnectorPattern,
            showFolderPicker, folderPickerTarget, handleFolderSelected, selectInitialDirectory, selectConnectorDirectory,
            loadKnowledgeBases, loadEmbeddingSpecs, handleProviderChange, handleDiscoverRemoteModels, handleProbeDimension,
            handleCreateSubmit, openConnectorsDrawer, loadCurrentConnectors, handleAddConnector, handleDeleteConnector,
            handleTriggerSync, handleSyncAllConnectors, getReachabilityTagType, getReachabilityText, handleDeleteKnowledgeBase,
            reconciliationTarget, openFolderReconciliation, onReconciliationSubmitted, getFolderReconciliation, applyFolderReconciliation,
            get FolderPickerModal() { return FolderPickerModal; },
            get NTag() { return NTag; },
            get NButton() { return NButton; },
            get BookOutline() { return BookOutline; },
            get CubeOutline() { return CubeOutline; },
            get FolderOutline() { return FolderOutline; },
            get GridOutline() { return GridOutline; },
            get LayersOutline() { return LayersOutline; },
            get PlayOutline() { return PlayOutline; },
            get TrashOutline() { return TrashOutline; },
            get RefreshOutline() { return RefreshOutline; },
            get AddOutline() { return AddOutline; },
            get SearchOutline() { return SearchOutline; },
            get SettingsOutline() { return SettingsOutline; }
        };
        return __returned__;
    }
});

component.template = `
  <n-space vertical :size="20">
    <!-- 顶部概览与操作栏 -->
    <n-card>
      <n-page-header title="知识库管理 (Physical Knowledge Bases)" subtitle="物理单库隔离 (kb.db) 架构，支持按库独立绑定本地/线上模型，彻底告别单库维度混杂">
        <template #extra>
          <n-space style="flex-wrap: wrap;">
            <n-button secondary @click="openSpecsModal">
              <template #icon><n-icon :component="SettingsOutline" /></template>
              规格管理
            </n-button>
            <n-button secondary @click="openAuditModal">
              <template #icon><n-icon :component="GridOutline" /></template>
              挂载审计
            </n-button>
            <n-button secondary @click="openKbJobsModal">
              <template #icon><n-icon :component="LayersOutline" /></template>
              作业与清理
            </n-button>
            <n-button @click="loadKnowledgeBases" :loading="loading">
              <template #icon><n-icon :component="RefreshOutline" /></template>
              刷新
            </n-button>
            <n-button type="primary" @click="showCreateModal = true">
              <template #icon><n-icon :component="AddOutline" /></template>
              新建知识库
            </n-button>
          </n-space>
        </template>
      </n-page-header>
    </n-card>

    <!-- 知识库卡片网格 -->
    <n-spin :show="loading">
      <n-grid cols="1 s:2 m:3" responsive="screen" :x-gap="16" :y-gap="16">
        <n-gi v-for="kb in knowledgeBases" :key="kb.id">
          <n-card :title="kb.name" hoverable>
            <template #header-extra>
              <n-space :size="6" align="center">
                <n-tag v-if="kb.isBookshelf || kb.kind === 'Bookshelf'" size="small" type="warning" :bordered="false" round>
                  🔒 书架·锁定
                </n-tag>
                <n-tag v-if="kbActiveJob(kb.id)" size="small" type="warning" round style="cursor: pointer" @click="openReindexDrawer(kb)">
                  ⏳ 重构中 {{ reindexBadgePercent(kb.id) }}%
                </n-tag>
                <n-tag :type="kb.enabled ? 'success' : 'default'" size="small">
                  {{ kb.enabled ? '已就绪' : '停用' }}
                </n-tag>
              </n-space>
            </template>

            <n-space vertical :size="12">
              <n-text depth="3">{{ kb.description || '暂无描述' }}</n-text>

              <n-descriptions :column="1" size="small" label-placement="left">
                <n-descriptions-item label="物理存储">
                  <n-text code>data/kbs/{{ kb.id }}/kb.db</n-text>
                </n-descriptions-item>
                <n-descriptions-item label="绑定模型">
                  <n-space align="center" :size="4">
                    <n-tooltip trigger="hover">
                      <template #trigger>
                        <n-tag :type="kb.embeddingSpecId === 'spec_lexical_only' ? 'success' : 'info'" size="small" style="cursor: help;">
                          <template #icon><n-icon :component="CubeOutline" /></template>
                          {{ kbModelLabel(kb) }}
                        </n-tag>
                      </template>
                      {{ kbModelHint(kb) }}
                    </n-tooltip>
                    <n-tag v-if="kb.embeddingSpecId === 'spec_lexical_only'" size="small" type="info" :bordered="false" round>免模型/0显存</n-tag>
                    <n-tag v-else-if="driftMap[kb.id]?.status === 'Aligned'" size="small" type="success" :bordered="false" round>对齐</n-tag>
                    <n-tag v-else-if="driftMap[kb.id]?.status === 'Drifted'" size="small" type="warning" round style="cursor: pointer" @click="openSwitchModelModal(kb)">偏离(建议重排)</n-tag>
                    <n-tag v-else-if="driftMap[kb.id]?.status === 'Customized'" size="small" type="info" :bordered="false" round>定制</n-tag>
                  </n-space>
                </n-descriptions-item>
                <n-descriptions-item label="分段策略">
                  <n-tooltip trigger="hover">
                    <template #trigger>
                      <n-tag size="small" type="default" style="cursor: help;">
                        <template #icon><n-icon :component="LayersOutline" /></template>
                        {{ chunkingSpecLabel(kb) }}
                      </n-tag>
                    </template>
                    {{ chunkingSpecHint(kb) }}
                  </n-tooltip>
                </n-descriptions-item>
                <n-descriptions-item label="连接器通道">
                  <n-text depth="2">{{ (connectorsMap[kb.id] || []).length }} 个数据源挂载</n-text>
                </n-descriptions-item>
              </n-descriptions>
            </n-space>

            <template #action>
              <n-space justify="space-between" align="center">
                <n-space size="small" align="center">
                  <n-button size="small" secondary @click="openSwitchModelModal(kb)">
                    <template #icon><n-icon :component="RefreshOutline" /></template>
                    {{ kb.embeddingSpecId === 'spec_lexical_only' ? '绑定模型' : '更换模型' }}
                  </n-button>
                  <n-button size="small" secondary type="warning" @click="openRechunkModal(kb)">
                    <template #icon><n-icon :component="LayersOutline" /></template>
                    重新分段
                  </n-button>
                  <n-button size="small" secondary @click="openExplorerDrawer(kb)">
                    <template #icon><n-icon :component="DocumentTextOutline" /></template>
                    文档切片
                  </n-button>
                  <n-button v-if="kb.isBookshelf || kb.kind === 'Bookshelf'" size="small" secondary type="warning" @click="router.push({ path: '/bookshelves', query: { shelfId: kb.id } })">
                    <template #icon><n-icon :component="BookOutline" /></template>
                    打开书架
                  </n-button>
                  <n-button size="small" secondary @click="openConnectorsDrawer(kb)">
                    <template #icon><n-icon :component="FolderOutline" /></template>
                    连接器 ({{ (connectorsMap[kb.id] || []).length }})
                  </n-button>
                  <n-button size="small" secondary @click="openEditModal(kb)">
                    <template #icon><n-icon :component="CreateOutline" /></template>
                    编辑
                  </n-button>
                  <n-button v-if="reindexGenerationMap[kb.id]?.canRollback && !kbActiveJob(kb.id)" size="small" secondary type="warning" @click="openReindexDrawer(kb)">
                    <template #icon><n-icon :component="RefreshOutline" /></template>
                    代次
                  </n-button>
                  <n-button size="small" type="primary" secondary @click="router.push('/search')">
                    <template #icon><n-icon :component="SearchOutline" /></template>
                    检索
                  </n-button>
                </n-space>
                <n-button size="small" quaternary type="error" @click="handleDeleteKnowledgeBase(kb)">
                  <template #icon><n-icon :component="TrashOutline" /></template>
                  删除
                </n-button>
              </n-space>
            </template>
          </n-card>
        </n-gi>
      </n-grid>

      <n-empty v-if="knowledgeBases.length === 0 && !loading" description="暂无知识库，请点击上方「新建知识库」创建首个物理隔离知识库" style="margin: 40px 0;">
        <template #extra>
          <n-button type="primary" @click="showCreateModal = true">
            <template #icon><n-icon :component="AddOutline" /></template>
            立即创建
          </n-button>
        </template>
      </n-empty>
    </n-spin>

    <!-- 新建知识库向导模态框 -->
    <n-modal v-model:show="showCreateModal" preset="card" title="新建知识库 (New Knowledge Base)" style="width: 680px; max-width: 95vw;" :mask-closable="false">
      <n-form label-placement="top">
        <n-form-item label="知识库名称" required>
          <n-input v-model:value="createForm.name" placeholder="例如：企业核心技术文档库 / 法律合同审查库" />
        </n-form-item>

        <n-form-item label="知识库描述">
          <n-input v-model:value="createForm.description" type="textarea" placeholder="描述此知识库的数据范畴与主要用途" :rows="2" />
        </n-form-item>

        <n-divider title-placement="left">向量空间规范 (Embedding & Vector Space)</n-divider>

        <n-form-item label="模型来源模式">
          <n-select
            v-model:value="createForm.bindingMode"
            :options="bindingModeOptions"
            class="binding-mode-select"
            style="width: 100%;"
          />
        </n-form-item>

        <!-- 模式一：系统默认模板 -->
        <div v-if="createForm.bindingMode === 'default'">
          <n-alert type="info" style="margin-bottom: 12px;">
            直接继承系统默认嵌入模型与宿主机 GPU/CPU 硬件加速。适合绝大多数通用知识库场景，零门槛秒级创建。
            <div style="margin-top: 6px;">
              本次将固化为：<b>{{ defaultTemplateModelLabel }}</b>
              <span style="opacity: .75;">（创建后仍可通过「更换模型」随时切换）</span>
            </div>
          </n-alert>
        </div>

        <!-- 模式二：本地已就绪模型 (硬门禁) -->
        <div v-else-if="createForm.bindingMode === 'local'">
          <div v-if="localSpecs.length === 0">
            <n-alert type="warning" style="margin-bottom: 12px;">
              <span>本地暂未检测到已就绪且启用的嵌入模型。</span>
              <n-button size="tiny" type="primary" secondary style="margin-left: 8px;" @click="goToModelManagement('embedding')">
                前往「模型管理」下载
              </n-button>
            </n-alert>
          </div>
          <n-form-item v-else label="选择本地嵌入模型">
            <n-select
              v-model:value="createForm.localSpecId"
              :options="localSpecs.map(s => ({ label: s.modelName + ' (' + s.dimension + ' 维) [本地 ONNX]', value: s.id }))"
              placeholder="选择已就绪的本地模型"
            />
          </n-form-item>
        </div>

        <!-- 模式三：集中式在线服务商统一资产 -->
        <div v-else-if="createForm.bindingMode === 'online'">
          <div v-if="onlineSpecs.length === 0">
            <n-alert type="warning" style="margin-bottom: 12px;">
              <span>尚未在系统中配置在线服务商（如 SiliconFlow、OpenAI、Ollama 等）。</span>
              <n-button size="tiny" type="primary" secondary style="margin-left: 8px;" @click="goToModelManagement('providers')">
                前往「模型管理」添加在线服务商
              </n-button>
            </n-alert>
          </div>
          <n-form-item v-else label="选择服务商纳管模型">
            <n-select
              v-model:value="createForm.onlineSpecId"
              :options="onlineSpecs.map(s => ({ label: s.modelName + ' (' + s.dimension + ' 维) [云端]', value: s.id }))"
              placeholder="从已接入的服务商模型资产中选择"
            />
          </n-form-item>
        </div>

        <!-- 模式四：纯词法免模型 -->
        <div v-else-if="createForm.bindingMode === 'lexical'">
          <n-alert type="success" style="margin-bottom: 12px;">
            ⚡ <b>纯词法检索模式</b>：利用内置 SQLite FTS5 建立多字段加权倒排索引（BM25F）。无需加载任何向量模型，零显存消耗，入库吞吐量提升 50~100 倍，极速检索专有名词与代码符号。日后可随时一键【绑定模型】平滑升级为混合检索。
          </n-alert>
        </div>

        <n-divider title-placement="left">自适应分段策略规范 (Chunking Strategy)</n-divider>

        <n-form-item label="分段策略预设">
          <n-select
            v-model:value="createForm.chunkingSpecId"
            :options="chunkingSpecOptions"
            placeholder="选择该知识库采用的语义分块策略"
          />
        </n-form-item>

        <n-divider title-placement="left">初始数据连接器 (可选)</n-divider>

        <n-grid cols="1 s:2" responsive="screen" :x-gap="12">
          <n-gi>
            <n-form-item label="本地目标文件夹路径">
              <n-input-group style="width: 100%;">
                <n-input v-model:value="createForm.initialFolder" placeholder="例如: D:\\Documents\\TechNotes" />
                <n-button secondary type="primary" @click="selectInitialDirectory">选择文件夹</n-button>
              </n-input-group>
            </n-form-item>
          </n-gi>
          <n-gi>
            <n-form-item label="文件匹配模式 (Glob)">
              <n-input v-model:value="createForm.initialPattern" placeholder="*.md,*.txt,*.pdf" />
            </n-form-item>
          </n-gi>
        </n-grid>
      </n-form>

      <template #footer>
        <n-space justify="flex-end">
          <n-button @click="showCreateModal = false">取消</n-button>
          <n-button type="primary" :loading="creating" @click="handleCreateSubmit">
            立即创建
          </n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 更换向量模型模态框 (蓝绿影子重构) -->
    <n-modal v-model:show="showSwitchModelModal" preset="card" :title="switchModelTargetKb?.embeddingSpecId === 'spec_lexical_only' ? '为纯词法库绑定向量模型 (平滑升级为混合检索)' : '更换知识库向量模型 (蓝绿影子重构)'" style="width: 580px; max-width: 95vw;" :mask-closable="false">
      <n-space vertical :size="16">
        <n-alert v-if="switchModelTargetKb?.embeddingSpecId === 'spec_lexical_only'" type="success">
          💡 <b>为纯词法库绑定向量模型 (平滑升级为混合检索)</b>：系统将在后台影子表中分批计算新模型的切片向量。<b>计算重构期间该知识库纯词法检索完全不受影响</b>，全部切片处理完毕后在单个事务内原子切换为混合检索。
        </n-alert>
        <n-alert v-else type="info">
          💡 <b>零停机蓝绿影子重构</b>：系统将在后台影子表中分批计算新模型的切片向量。<b>计算重构期间该知识库检索完全不受影响</b>，全部切片处理完毕后在单个事务内原子切换生效。
        </n-alert>
        <n-descriptions :column="1" size="small" label-placement="left">
          <n-descriptions-item label="知识库名称">
            <n-text strong>{{ switchModelTargetKb?.name }}</n-text>
          </n-descriptions-item>
          <n-descriptions-item label="当前向量规格">
            <n-tag size="small" type="default">{{ switchModelTargetKb?.embeddingSpecId }}</n-tag>
          </n-descriptions-item>
          <n-descriptions-item label="配置健康状态">
            <n-tag v-if="driftMap[switchModelTargetKb?.id]?.status === 'Aligned'" size="small" type="success" :bordered="false" round>🟢 已对齐 (Aligned)</n-tag>
            <n-tag v-else-if="driftMap[switchModelTargetKb?.id]?.status === 'Drifted'" size="small" type="warning" round>🟡 全局模型已升级 (Drifted) - 建议重构</n-tag>
            <n-tag v-else-if="driftMap[switchModelTargetKb?.id]?.status === 'Customized'" size="small" type="info" :bordered="false" round>🔵 自定义独立模型 (Customized)</n-tag>
            <n-text v-else depth="3">探测中...</n-text>
          </n-descriptions-item>
        </n-descriptions>
        <n-form label-placement="top">
          <n-form-item label="目标向量模型规格 (Target Embedding Spec)" required>
            <n-select
              v-model:value="selectedTargetSpecId"
              :options="allEmbeddingModelOptions"
              placeholder="请选择要迁移的目标向量模型规格"
            />
          </n-form-item>
        </n-form>
      </n-space>
      <template #footer>
        <n-space justify="space-between" align="center" style="width: 100%;">
          <div>
            <n-button
              v-if="switchModelTargetKb?.embeddingSpecId !== 'spec_lexical_only'"
              type="warning"
              secondary
              :loading="unbinding"
              @click="handleUnbindModel"
            >
              解绑模型 (降级为纯词法)
            </n-button>
          </div>
          <n-space>
            <n-button @click="showSwitchModelModal = false">取消</n-button>
            <n-button type="primary" :loading="reindexing" @click="handleTriggerReindex">
              {{ switchModelTargetKb?.embeddingSpecId === 'spec_lexical_only' ? '确认绑定并计算切片向量' : '确认开始后台影子重构' }}
            </n-button>
          </n-space>
        </n-space>
      </template>
    </n-modal>

    <!-- 重构索引作业进度抽屉 -->
    <n-drawer v-model:show="showReindexDrawer" :placement="isMobile ? 'bottom' : 'right'" :width="isMobile ? '100%' : 520" :height="isMobile ? '85dvh' : '100%'" @after-leave="onReindexDrawerClosed">
      <n-drawer-content :title="'重构索引进度 - ' + (reindexKb?.name || '')" closable>
        <div class="reindex-drawer-body">
          <div class="reindex-hero" :class="'is-' + (reindexJob?.status || 'idle').toLowerCase()">
            <div class="reindex-hero-icon">
              {{ reindexJob?.status === 'Succeeded' ? '✓' : reindexJob?.status === 'Failed' ? '✕' : reindexJob?.status === 'Cancelled' ? '◼' : reindexActive ? '⚡' : '◇' }}
            </div>
            <div class="reindex-hero-text">
              <div class="reindex-hero-title">{{ reindexStatusLabel }}</div>
              <div class="reindex-hero-sub">
                {{ reindexPhaseLabel }}<span v-if="reindexActive"> · 预计剩余 {{ reindexEtaText }}</span>
              </div>
            </div>
            <n-tag v-if="reindexJob?.id" size="small" :bordered="false" class="reindex-job-id">{{ reindexJob.id }}</n-tag>
          </div>

          <n-progress
            type="line"
            :percentage="reindexPercent"
            :status="reindexProgressStatus"
            :processing="reindexActive"
            :height="16"
            :border-radius="8"
            indicator-placement="inside"
          />

          <div class="reindex-stats">
            <div class="reindex-stat">
              <b>{{ reindexJob?.processedUnits ?? 0 }}</b>
              <span>已处理切片</span>
            </div>
            <div class="reindex-stat">
              <b>{{ reindexJob?.totalUnits ?? 0 }}</b>
              <span>切片总数</span>
            </div>
            <div class="reindex-stat">
              <b>{{ reindexSpeedText }}</b>
              <span>编码速度</span>
            </div>
            <div class="reindex-stat">
              <b>{{ reindexEtaText }}</b>
              <span>预计剩余</span>
            </div>
          </div>

          <div class="reindex-phases">
            <div v-for="step in reindexPhaseSteps" :key="step.key" class="reindex-phase" :class="'is-' + step.state">
              <span class="reindex-phase-dot"></span>
              <span class="reindex-phase-label">{{ step.label }}</span>
            </div>
          </div>

          <n-alert v-if="reindexJob?.status === 'Failed'" type="error" title="作业失败" style="margin-bottom: 12px;">
            {{ reindexJob.errorMessage || '未知错误' }}
          </n-alert>
          <n-alert v-else-if="reindexJob?.status === 'Cancelled'" type="warning" style="margin-bottom: 12px;">
            作业已取消，影子表已清理。旧代索引全程未受影响，可随时重新触发重构。
          </n-alert>
          <n-alert v-else-if="reindexActive" type="info" style="margin-bottom: 12px;">
            零停机蓝绿影子重构：编码期间旧代索引持续服务检索；全部切片通过门禁后在单事务内原子换表。可关闭抽屉，作业在后端独立执行，重新打开页面可续看进度。
          </n-alert>
          <n-alert v-else-if="reindexJob?.status === 'Succeeded'" type="success" style="margin-bottom: 12px;">
            重构完成，新代向量已原子生效。上一代索引已保留，如有异常可在下方一键回滚。
          </n-alert>
          <n-alert v-else type="default" style="margin-bottom: 12px;">
            当前没有进行中的重构作业。
          </n-alert>

          <n-descriptions v-if="reindexGeneration" :column="1" size="small" label-placement="left" bordered>
            <n-descriptions-item label="当前生效规格">
              <n-text code>{{ reindexGeneration.activeSpecId || '无 (纯词法)' }}</n-text>
            </n-descriptions-item>
            <n-descriptions-item label="生效向量数">{{ reindexGeneration.activeVectorCount }}</n-descriptions-item>
            <n-descriptions-item label="影子表">
              <n-tag size="small" :type="reindexGeneration.shadowExists ? 'warning' : 'default'" :bordered="false">
                {{ reindexGeneration.shadowExists ? reindexGeneration.shadowRowCount + ' 行 (重构中/可续跑)' : '无' }}
              </n-tag>
            </n-descriptions-item>
            <n-descriptions-item label="上一代规格">
              <n-text code>{{ reindexGeneration.previousSpecId || '无' }}</n-text>
            </n-descriptions-item>
          </n-descriptions>
        </div>

        <template #footer>
          <n-space justify="space-between" align="center" style="width: 100%;">
            <n-button
              v-if="canRollback"
              type="warning"
              secondary
              :loading="reindexRollingBack"
              @click="handleRollbackReindex"
            >
              回滚至上一代
            </n-button>
            <span v-else></span>
            <n-space>
              <n-button v-if="reindexActive" type="error" secondary :loading="reindexCancelling" :disabled="!canCancel" @click="handleCancelReindex">
                取消作业
              </n-button>
              <n-button @click="showReindexDrawer = false">关闭</n-button>
            </n-space>
          </n-space>
        </template>
      </n-drawer-content>
    </n-drawer>

    <!-- 连接器管理抽屉 -->
    <n-drawer v-model:show="showConnectorDrawer" :placement="isMobile ? 'bottom' : 'right'" :width="isMobile ? '100%' : 560" :height="isMobile ? '85dvh' : '100%'">
      <n-drawer-content :title="'连接器管理 - ' + (currentKb?.name || '')">
        <n-space vertical :size="16">
          <n-alert v-if="currentKb?.isBookshelf || currentKb?.kind === 'Bookshelf'" type="warning">
            🔒 当前知识库为「快速书架」托管模式：内部文件夹源已锁定，禁止手动新增、修改、重绑或删除连接器；请前往「快速书架」执行文件上传与删除。
          </n-alert>
          <n-alert v-else type="info">
            连接器是知识库的数据输入管道。一个知识库可挂载多个本地目录，各目录变更将增量同步到此库专属的底层数据库中。
          </n-alert>

          <!-- 添加新连接器表单 -->
          <n-card v-if="!(currentKb?.isBookshelf || currentKb?.kind === 'Bookshelf')" title="挂载本地新目录" size="small">
            <n-space vertical :size="10">
              <n-input-group style="width: 100%;">
                <n-input v-model:value="newConnectorPath" placeholder="本地完整路径 (如 E:\\Notes)" />
                <n-button secondary type="primary" @click="selectConnectorDirectory">选择文件夹</n-button>
              </n-input-group>
              <n-input v-model:value="newConnectorPattern" placeholder="文件规则 (默认 *.md,*.txt,*.pdf)" />
              <n-button type="primary" block @click="handleAddConnector">
                <template #icon><n-icon :component="AddOutline" /></template>
                添加连接器
              </n-button>
            </n-space>
          </n-card>

          <!-- 已挂载连接器列表 -->
          <n-card title="已挂载连接器列表" size="small">
            <template #header-extra>
              <n-button v-if="currentConnectors.length > 0" size="small" type="primary" secondary @click="handleSyncAllConnectors">
                <template #icon><n-icon :component="PlayOutline" /></template>
                同步全部连接器
              </n-button>
            </template>
            <n-spin :show="loadingConnectors">
              <n-list v-if="currentConnectors.length > 0">
                <n-list-item
                  v-for="conn in currentConnectors"
                  :key="conn.id"
                  :id="'connector-' + conn.id"
                  :style="isFocusedConnector(conn) ? 'background: rgba(24,160,88,0.14); border-radius: 4px;' : ''"
                >
                  <n-thing :title="conn.targetPath">
                    <template #description>
                      <n-space align="center" :size="8" style="margin-top: 4px;">
                        <n-tag v-if="conn.isManaged" size="small" type="warning" :bordered="false" round>
                          🔒 系统托管·只增删
                        </n-tag>
                        <n-tag v-else size="small" type="default" :bordered="false" round>
                          来源：{{ getConnectorOrigin(conn) }}
                        </n-tag>
                        <n-tooltip :trigger="isMobile ? 'click' : 'hover'">
                          <template #trigger>
                            <n-tag size="small" :type="getReachabilityTagType(conn)" :bordered="false" round style="cursor: pointer;">
                              {{ getReachabilityText(conn) }}
                            </n-tag>
                          </template>
                          <span>{{ conn.diagnosticMessage || (conn.isReachable ? '物理目录正常访问' : '目录未就绪或无法访问') }}</span>
                        </n-tooltip>
                        <n-tag size="small" type="info" :bordered="false" round>
                          文档: {{ conn.documentCount || 0 }}
                        </n-tag>
                        <n-tag size="small" type="default" :bordered="false" round>
                          切片: {{ conn.chunkCount || 0 }}
                        </n-tag>
                        <n-text depth="3" style="font-size: 12px;">规则: {{ conn.filePattern || '全部文件' }}</n-text>
                      </n-space>
                    </template>
                    <template #header-extra>
                      <n-space>
                        <n-button size="small" type="primary" secondary @click="handleTriggerSync(currentKb.id, conn.id)">
                          <template #icon><n-icon :component="PlayOutline" /></template>
                          立即同步
                        </n-button>
                        <n-button v-if="['folder', 'localfolder'].includes(conn.kind?.toLowerCase())" size="small" secondary @click="openFolderReconciliation(conn)">
                          对账预览
                        </n-button>
                        <n-button v-if="!conn.isManaged" size="small" secondary @click="openEditConnectorModal(conn)">
                          <template #icon><n-icon :component="CreateOutline" /></template>
                          编辑
                        </n-button>
                        <n-button v-if="!conn.isManaged" size="small" tertiary type="info" @click="viewInSourceManagement(conn)">
                          在源管理中查看
                        </n-button>
                        <n-button v-if="!conn.isManaged" size="small" quaternary type="error" @click="handleDeleteConnector(conn)">
                          <template #icon><n-icon :component="TrashOutline" /></template>
                        </n-button>
                      </n-space>
                    </template>
                  </n-thing>
                </n-list-item>
              </n-list>
              <n-empty v-else description="暂无挂载连接器" />
            </n-spin>
          </n-card>
        </n-space>
      </n-drawer-content>
    </n-drawer>

    <folder-reconciliation-modal v-if="reconciliationTarget" :target="reconciliationTarget"
      :load-preview="getFolderReconciliation" :submit-plan="applyFolderReconciliation"
      @close="reconciliationTarget = null" @submitted="onReconciliationSubmitted" />

    <!-- Folder Picker Modal for Web Mode -->
    <folder-picker-modal
      v-model:show="showFolderPicker"
      :initial-path="folderPickerTarget === 'initial' ? createForm.initialFolder : newConnectorPath"
      @select="handleFolderSelected"
    />
  
    <!-- 编辑知识库模态框 -->
    <n-modal v-model:show="showEditModal" preset="card" title="编辑知识库设置" style="width: 560px; max-width: 95vw;">
      <n-form :model="editForm" :label-placement="isMobile ? 'top' : 'left'" label-width="110">
        <n-form-item label="知识库名称" required>
          <n-input v-model:value="editForm.name" placeholder="请输入知识库名称" />
        </n-form-item>
        <n-form-item label="知识库描述">
          <n-input v-model:value="editForm.description" type="textarea" :rows="2" placeholder="知识库简介与用途说明" />
        </n-form-item>
        <n-form-item label="启用状态">
          <n-switch v-model:value="editForm.enabled">
            <template #checked>已启用 (参与检索与监控)</template>
            <template #unchecked>已停用 (暂停服务)</template>
          </n-switch>
        </n-form-item>
        <n-form-item label="模型规格 ID">
          <n-input v-model:value="editForm.embeddingSpecId" placeholder="例如 bge-m3-default" />
        </n-form-item>
        <n-form-item label="分段策略预设">
          <n-select v-model:value="editForm.chunkingSpecId" :options="chunkingSpecOptions" placeholder="选择分段策略" />
        </n-form-item>
      </n-form>
      <template #footer>
        <n-space justify="end">
          <n-button @click="showEditModal = false">取消</n-button>
          <n-button type="primary" :loading="updatingKb" @click="handleUpdateKbSubmit">保存修改</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 重新分段模态框 -->
    <n-modal v-model:show="showRechunkModal" preset="card" title="知识库重新分段与重索引 (Re-chunking & Re-indexing)" style="width: 580px; max-width: 95vw;" :mask-closable="false">
      <n-space vertical :size="16">
        <n-alert v-if="rechunkTargetKb?.embeddingSpecId === 'spec_lexical_only'" type="info">
          💡 <b>纯词法重新分段全生命周期</b>：当前知识库为纯词法模式，重新分段不会触发向量计算，耗时极短（仅需毫秒级重构 SQLite FTS5 倒排索引）。分段大小建议控制在 400~800 Tokens，以保证最佳 BM25 词频饱和度与下游大模型问答上下文效果。
        </n-alert>
        <n-alert v-else type="warning">
          💡 <b>重新分段全生命周期</b>：系统将依据目标策略重新扫描并切分该知识库所有挂载文档，<b>重新计算语法块保护、行号区间（Start/EndLine）与标题层级</b>，并同步更新向量与词法索引。
        </n-alert>
        <n-descriptions :column="1" size="small" label-placement="left">
          <n-descriptions-item label="知识库名称">
            <b>{{ rechunkTargetKb?.name }}</b>
          </n-descriptions-item>
          <n-descriptions-item label="当前绑定模型">
            <n-tag size="small" :type="rechunkTargetKb?.embeddingSpecId === 'spec_lexical_only' ? 'success' : 'primary'">
              {{ rechunkTargetKb?.embeddingSpecId === 'spec_lexical_only' ? '纯词法 (FTS5 BM25 - 免模型)' : (rechunkTargetKb?.embeddingSpecId || 'default-spec') }}
            </n-tag>
          </n-descriptions-item>
          <n-descriptions-item label="当前分段规格">
            <n-space vertical :size="4">
              <n-space align="center" :size="6">
                <n-tag size="small" type="info">{{ rechunkCurrentSpec?.displayName || rechunkTargetKb?.chunkingSpecId || 'spec_chunk_default' }}</n-tag>
                <n-text depth="3" style="font-size: 12px">{{ rechunkTargetKb?.chunkingSpecId || 'spec_chunk_default' }}</n-text>
              </n-space>
              <n-text v-if="rechunkCurrentSpec" depth="3" style="font-size: 12px">
                {{ formatChunkingSpecSummary(rechunkCurrentSpec) }}
              </n-text>
            </n-space>
          </n-descriptions-item>
        </n-descriptions>
        <n-form label-placement="top">
          <n-form-item label="目标分段策略预设 (Target Chunking Strategy)" required>
            <n-select v-model:value="selectedRechunkSpecId" :options="chunkingSpecOptions" placeholder="请选择目标分段策略" />
          </n-form-item>
          <n-card v-if="rechunkTargetSpec" size="small" embedded style="margin-top: 4px;">
            <n-space vertical :size="4">
              <n-text strong style="font-size: 12px">{{ rechunkTargetSpec.displayName }}（{{ rechunkTargetSpec.id }}）</n-text>
              <n-text depth="3" style="font-size: 12px">{{ rechunkTargetSpec.description }}</n-text>
              <n-text depth="2" style="font-size: 12px">{{ formatChunkingSpecSummary(rechunkTargetSpec) }}</n-text>
            </n-space>
          </n-card>
        </n-form>
      </n-space>
      <template #footer>
        <n-space justify="flex-end">
          <n-button @click="showRechunkModal = false">取消</n-button>
          <n-button type="warning" :loading="rechunking" @click="handleTriggerRechunk">
            确认并启动全库重新分段
          </n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 编辑连接器模态框 -->
    <n-modal v-model:show="showEditConnectorModal" preset="card" title="编辑连接器规则" style="width: 540px; max-width: 95vw;">
      <n-form :model="editConnForm" :label-placement="isMobile ? 'top' : 'left'" label-width="100">
        <n-form-item label="目标路径" required>
          <n-input v-model:value="editConnForm.targetPath" placeholder="本地绝对路径" />
        </n-form-item>
        <n-form-item label="文件过滤模式">
          <n-input v-model:value="editConnForm.filePattern" placeholder="例如 *.md,*.txt,*.pdf" />
        </n-form-item>
        <n-form-item label="启用同步">
          <n-switch v-model:value="editConnForm.enabled" />
        </n-form-item>
      </n-form>
      <template #footer>
        <n-space justify="end">
          <n-button @click="showEditConnectorModal = false">取消</n-button>
          <n-button type="primary" :loading="updatingConn" @click="handleUpdateConnectorSubmit">保存连接器</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 文档与切片精细化治理抽屉 (Documents & Chunks HITL Explorer) -->
    <n-drawer v-model:show="showExplorerDrawer" :placement="isMobile ? 'bottom' : 'right'" :width="isMobile ? '100%' : 900" :height="isMobile ? '90dvh' : '100%'">
      <n-drawer-content :title="'知识库治理与切片微调 - ' + (explorerKb ? explorerKb.name : '')" closable>
        <n-tabs v-model:value="explorerTab" type="line" animated>
          <!-- 文档视图 -->
          <n-tab-pane name="documents" tab="收录文档列表">
            <n-space vertical :size="12">
              <n-space :vertical="isMobile" justify="space-between" align="center">
                <n-input v-model:value="docSearch" placeholder="搜索文档名或路径..." clearable @keydown.enter="loadExplorerDocuments" :style="{ width: isMobile ? '100%' : '300px' }">
                  <template #prefix><n-icon :component="SearchOutline" /></template>
                </n-input>
                <n-space>
                  <n-button type="primary" size="small" @click="showAddDocModal = true">
                    <template #icon><n-icon :component="AddOutline" /></template>
                    + 录入单篇文档
                  </n-button>
                  <n-button secondary size="small" @click="loadExplorerDocuments" :loading="loadingDocs">
                    <template #icon><n-icon :component="RefreshOutline" /></template>
                    刷新文档
                  </n-button>
                </n-space>
              </n-space>

              <n-spin :show="loadingDocs">
                <div v-if="documents.length === 0" style="padding: 40px 0; text-align: center;">
                  <n-text depth="3">暂无收录文档</n-text>
                </div>
                <n-list v-else hoverable clickable>
                  <n-list-item v-for="doc in documents" :key="doc.id">
                    <n-thing :title="doc.sourceKey" :description="'ID: ' + doc.id">
                      <template #header-extra>
                        <n-space align="center">
                          <n-tooltip v-if="doc.chunkCount === 0 && (doc.parseStatus === 'ScannedRequiresOcr' || (doc.sourceKey && doc.sourceKey.toLowerCase().endsWith('.pdf')))" trigger="hover">
                            <template #trigger>
                              <n-tag size="small" type="warning">扫描件 (需OCR)</n-tag>
                            </template>
                            {{ doc.diagnosticMessage || '该文档为扫描版或图片型PDF，无数字文本层，当前未配置OCR引擎' }}
                          </n-tooltip>
                          <n-tag v-else-if="doc.chunkCount === 0 && doc.parseStatus === 'EmptyDocument'" size="small" type="default">
                            空文档
                          </n-tag>
                          <n-tooltip v-else-if="doc.chunkCount === 0 && doc.parseStatus === 'ExtractionFailed'" trigger="hover">
                            <template #trigger>
                              <n-tag size="small" type="error">解析失败</n-tag>
                            </template>
                            {{ doc.diagnosticMessage || '文档解析发生异常' }}
                          </n-tooltip>
                          <n-tooltip v-else-if="doc.chunkCount === 0 && doc.parseStatus === 'QualityRejected'" trigger="hover">
                            <template #trigger>
                              <n-tag size="small" type="error">质量未达标</n-tag>
                            </template>
                            {{ doc.diagnosticMessage || '切片包含过多语法噪音或乱码，被门禁拦截' }}
                          </n-tooltip>
                          <n-tag v-else-if="doc.chunkCount === 0" size="small" type="warning">
                            0 个切片
                          </n-tag>
                          <n-tag v-else size="small" type="info">{{ doc.chunkCount }} 个切片</n-tag>
                          <n-tag size="small" type="default">v{{ doc.documentVersion }}</n-tag>
                        </n-space>
                      </template>
                      <template #action>
                        <n-space justify="space-between" align="center">
                          <n-text depth="3" style="font-size: 12px">更新时间: {{ new Date(doc.updatedAt).toLocaleString() }}</n-text>
                          <n-space size="small">
                            <n-button size="small" secondary type="primary" @click="filterChunksByDoc(doc)">
                              查看切片
                            </n-button>
                            <n-button v-if="doc.sourceKey && isOcrSupportedDoc(doc.sourceKey)" size="small" quaternary type="info" :loading="ocrDocId === doc.id" @click="handleOcrDoc(doc)">
                              OCR识别
                            </n-button>
                            <n-button size="small" quaternary type="warning" :loading="rechunkingDocId === doc.id" @click="handleRechunkDoc(doc)">
                              重新切片
                            </n-button>
                            <n-button size="small" quaternary type="error" @click="handleDeleteDoc(doc)">
                              删除文档
                            </n-button>
                          </n-space>
                        </n-space>
                      </template>
                    </n-thing>
                  </n-list-item>
                </n-list>
              </n-spin>

              <n-pagination
                v-if="docTotal > docPageSize"
                v-model:page="docPage"
                :page-size="docPageSize"
                :item-count="docTotal"
                @update:page="loadExplorerDocuments"
              />
            </n-space>
          </n-tab-pane>

          <!-- 切片管理与纠错视图 -->
          <n-tab-pane name="chunks" tab="切片管理与纠错 (HITL)">
            <n-space vertical :size="12">
              <n-space :vertical="isMobile" justify="space-between" align="center">
                <n-space align="center" :size="12">
                  <n-input v-model:value="chunkSearch" placeholder="搜索切片内容..." clearable @keydown.enter="loadExplorerChunks" :style="{ width: isMobile ? '100%' : '260px' }">
                    <template #prefix><n-icon :component="SearchOutline" /></template>
                  </n-input>
                  <n-tag v-if="chunkDocFilter" closable @close="chunkDocFilter = null; loadExplorerChunks()">
                    过滤文档: {{ documents.find(d => d.id === chunkDocFilter)?.sourceKey || chunkDocFilter.slice(0, 8) }}
                  </n-tag>
                  <n-checkbox v-model:checked="chunkEnabledOnly" @update:checked="loadExplorerChunks">
                    仅有效切片
                  </n-checkbox>
                </n-space>
                <n-space align="center">
                  <n-button type="primary" size="small" @click="showAddChunkModal = true">
                    <template #icon><n-icon :component="AddOutline" /></template>
                    + 手动添加分段
                  </n-button>
                  <n-button secondary size="small" @click="loadExplorerChunks" :loading="loadingChunks">
                    <template #icon><n-icon :component="RefreshOutline" /></template>
                    刷新
                  </n-button>
                </n-space>
              </n-space>

              <n-spin :show="loadingChunks">
                <div v-if="chunks.length === 0" style="padding: 40px 0; text-align: center;">
                  <n-text depth="3">暂无匹配分块记录</n-text>
                </div>
                <div v-else style="display: flex; flex-direction: column; gap: 12px;">
                  <n-card v-for="chk in chunks" :key="chk.id" size="small" :bordered="true" style="border-radius: 6px;">
                    <template #header>
                      <n-space align="center" justify="space-between">
                        <n-space align="center" :size="8">
                          <n-tag size="small" type="default">#{{ chk.ordinal }}</n-tag>
                          <n-tag size="small" type="info">{{ chk.tokenCount }} 字/Tokens</n-tag>
                          <n-tag size="small" :type="chk.hasVector ? 'success' : 'warning'">
                            {{ chk.hasVector ? '向量就绪' : '无向量' }}
                          </n-tag>
                          <n-tag v-if="chk.startLine > 0" size="small" :bordered="false">行 {{ chk.startLine }}-{{ chk.endLine }}</n-tag>
                          <n-text v-if="chk.headingPath" depth="3" style="font-size: 12px;">/ {{ chk.headingPath }}</n-text>
                          <n-text v-if="chk.documentSourceKey" depth="3" style="font-size: 12px;">[{{ chk.documentSourceKey }}]</n-text>
                        </n-space>
                        <n-space align="center" :size="8">
                          <n-switch :value="chk.enabled" size="small" @update:value="val => handleToggleChunk(chk, val)">
                            <template #checked>已启用</template>
                            <template #unchecked>已下线</template>
                          </n-switch>
                          <n-button v-if="editingChunkId !== chk.id" size="tiny" secondary @click="startEditChunk(chk)">
                            <template #icon><n-icon :component="CreateOutline" /></template>
                            微调
                          </n-button>
                          <n-button size="tiny" quaternary type="error" @click="handleDeleteChunk(chk)">
                            <template #icon><n-icon :component="TrashOutline" /></template>
                          </n-button>
                        </n-space>
                      </n-space>
                    </template>

                    <!-- 查看模式 -->
                    <div v-if="editingChunkId !== chk.id" style="white-space: pre-wrap; font-size: 13px; line-height: 1.6; color: #ddd; max-height: 180px; overflow-y: auto;">
                      {{ chk.text }}
                    </div>

                    <!-- 原地编辑模式 (HITL) -->
                    <div v-else style="display: flex; flex-direction: column; gap: 8px;">
                      <n-input
                        v-model:value="editingChunkText"
                        type="textarea"
                        :autosize="{ minRows: 3, maxRows: 8 }"
                        placeholder="编辑切片文本内容..."
                      />
                      <n-space justify="space-between" align="center">
                        <n-checkbox v-model:checked="recomputeEmbeddingImmediately">
                          即时重算密集向量 (300ms 刷新)
                        </n-checkbox>
                        <n-space size="small">
                          <n-button size="small" @click="cancelEditChunk">取消</n-button>
                          <n-button size="small" type="primary" :loading="savingChunk" @click="saveEditChunk(chk)">
                            保存修改并重新索引
                          </n-button>
                        </n-space>
                      </n-space>
                    </div>
                  </n-card>
                </div>
              </n-spin>

              <n-pagination
                v-if="chunkTotal > chunkPageSize"
                v-model:page="chunkPage"
                :page-size="chunkPageSize"
                :item-count="chunkTotal"
                @update:page="loadExplorerChunks"
              />
            </n-space>
          </n-tab-pane>

          <!-- 词法倒排索引诊断与修复 -->
          <n-tab-pane name="lexical" tab="词法倒排自检">
            <n-space vertical :size="14">
              <n-space justify="space-between" align="center" style="flex-wrap: wrap;">
                <n-space align="center">
                  <n-button size="small" secondary :loading="lexicalLoading" @click="loadLexicalStatus()">刷新索引状态</n-button>
                  <n-button size="small" type="primary" secondary :loading="lexicalMutating" @click="handleBackfillLexical(false)">增量补齐 Backfill</n-button>
                  <n-popconfirm @positive-click="handleBackfillLexical(true)">
                    <template #trigger>
                      <n-button size="small" type="warning" secondary :loading="lexicalMutating">全量重建索引</n-button>
                    </template>
                    确定清空并全量重建当前知识库的 FTS5 词法倒排索引吗？
                  </n-popconfirm>
                  <n-button size="small" type="info" secondary :loading="lexicalMutating" @click="handleRepairLexical">去重与段合并 (Repair)</n-button>
                </n-space>
              </n-space>
              <n-spin :show="lexicalLoading">
                <n-empty v-if="!lexicalStatus" description="暂未读取到词法倒排状态" />
                <n-descriptions v-else :column="2" size="small" label-placement="left" bordered>
                  <n-descriptions-item label="状态">
                    <n-tag size="small" :type="lexicalStatus.status === 'Ready' ? 'success' : 'warning'">{{ lexicalStatus.status }}</n-tag>
                  </n-descriptions-item>
                  <n-descriptions-item label="分词器版本">{{ lexicalStatus.tokenizerVersion || '-' }}</n-descriptions-item>
                  <n-descriptions-item label="已建索引切片">{{ lexicalStatus.indexedCount ?? 0 }} / {{ lexicalStatus.chunkCount ?? 0 }} ({{ lexicalStatus.progressPercent ?? 100 }}%)</n-descriptions-item>
                  <n-descriptions-item label="代次 (Content / Lexical)">{{ lexicalStatus.contentGeneration ?? 0 }} / {{ lexicalStatus.lexicalGeneration ?? 0 }}</n-descriptions-item>
                </n-descriptions>
              </n-spin>
            </n-space>
          </n-tab-pane>
        </n-tabs>
      </n-drawer-content>
    </n-drawer>

    <!-- 手动添加切片模态框 -->
    <n-modal v-model:show="showAddChunkModal" preset="card" title="手动补充知识分段" style="width: 600px; max-width: 95vw;">
      <n-form :model="newChunkForm" label-placement="top">
        <n-form-item label="分段文本内容 (将即时计算向量并加入 BM25 索引)" required>
          <n-input
            v-model:value="newChunkForm.text"
            type="textarea"
            :autosize="{ minRows: 5, maxRows: 10 }"
            placeholder="输入规章制度、问答对或业务知识补充项..."
          />
        </n-form-item>
      </n-form>
      <template #footer>
        <n-space justify="end">
          <n-button @click="showAddChunkModal = false">取消</n-button>
          <n-button type="primary" :loading="addingChunk" @click="handleAddChunk">确认添加</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 手动录入单篇文档模态框 -->
    <n-modal v-model:show="showAddDocModal" preset="card" title="录入单篇文档并自动分块" style="width: 640px; max-width: 95vw;">
      <n-form :model="newDocForm" label-placement="top">
        <n-form-item label="文档标识或路径 (SourceKey)" required>
          <n-input v-model:value="newDocForm.sourceKey" placeholder="例如: docs/quickstart.md 或 manual/faq.txt" />
        </n-form-item>
        <n-form-item label="文档正文内容" required>
          <n-input
            v-model:value="newDocForm.content"
            type="textarea"
            :autosize="{ minRows: 6, maxRows: 14 }"
            placeholder="输入文档的 Markdown 或纯文本正文内容，系统将根据分块策略自动切分并构建词法索引..."
          />
        </n-form-item>
      </n-form>
      <template #footer>
        <n-space justify="end">
          <n-button @click="showAddDocModal = false">取消</n-button>
          <n-button type="primary" :loading="addingDoc" @click="handleAddDoc">确认录入并切片</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 规格库管理模态框 (EmbeddingSpec & ChunkingSpec) -->
    <n-modal v-model:show="showSpecsModal" preset="card" title="嵌入模型与分段策略规格库 (Specs CRUD)" style="width: 880px; max-width: 95vw;">
      <n-tabs v-model:value="specsTab" type="line">
        <n-tab-pane name="embedding" tab="嵌入规格 (EmbeddingSpec)">
          <n-space vertical :size="14">
            <n-list size="small" bordered style="max-height: 220px; overflow-y: auto;">
              <n-list-item v-for="spec in embeddingSpecs" :key="spec.id">
                <n-space justify="space-between" align="center" style="width: 100%;">
                  <div>
                    <strong>{{ spec.modelName }}</strong> <n-text depth="3">({{ spec.id }})</n-text>
                    <n-tag size="tiny" type="info" style="margin-left: 6px;">{{ spec.dimension }}d / {{ spec.metric }}</n-tag>
                    <n-tag v-if="spec.enableDualChannel" size="tiny" type="warning" style="margin-left: 4px;">双通道</n-tag>
                  </div>
                  <n-space size="small">
                    <n-button size="tiny" secondary @click="editEmbeddingSpec(spec)">编辑</n-button>
                    <n-popconfirm v-if="spec.id !== 'spec_lexical_only'" @positive-click="handleDeleteEmbeddingSpec(spec.id)">
                      <template #trigger>
                        <n-button size="tiny" type="error" secondary>删除</n-button>
                      </template>
                      确定删除嵌入规格 {{ spec.id }} 吗？
                    </n-popconfirm>
                  </n-space>
                </n-space>
              </n-list-item>
            </n-list>
            <n-divider style="margin: 4px 0">{{ embeddingSpecForm.isEdit ? '编辑规格: ' + embeddingSpecForm.id : '新建嵌入规格' }}</n-divider>
            <n-form label-placement="left" label-width="110" size="small">
              <n-space style="flex-wrap: wrap;" :size="10">
                <n-form-item label="规格 ID"><n-input v-model:value="embeddingSpecForm.id" :disabled="embeddingSpecForm.isEdit" placeholder="留空自动生成" style="width: 180px" /></n-form-item>
                <n-form-item label="模型名" required><n-input v-model:value="embeddingSpecForm.modelName" placeholder="如 bge-m3 或 text-embedding-3" style="width: 220px" /></n-form-item>
                <n-form-item label="维度"><n-input-number v-model:value="embeddingSpecForm.dimension" :min="0" :max="8192" style="width: 120px" /></n-form-item>
                <n-form-item label="距离度量"><n-input v-model:value="embeddingSpecForm.metric" placeholder="cosine" style="width: 110px" /></n-form-item>
              </n-space>
              <n-space style="flex-wrap: wrap;" :size="10">
                <n-form-item label="MaxTokens"><n-input-number v-model:value="embeddingSpecForm.maxTokens" :min="64" :max="32768" style="width: 120px" /></n-form-item>
                <n-form-item label="Query前缀"><n-input v-model:value="embeddingSpecForm.queryPrefix" placeholder="可选" style="width: 180px" /></n-form-item>
                <n-form-item label="Doc前缀"><n-input v-model:value="embeddingSpecForm.documentPrefix" placeholder="可选" style="width: 180px" /></n-form-item>
                <n-form-item label="双通道"><n-switch v-model:value="embeddingSpecForm.enableDualChannel" /></n-form-item>
              </n-space>
              <n-space justify="end">
                <n-button size="small" @click="resetEmbeddingSpecForm">重置</n-button>
                <n-button size="small" type="primary" :loading="savingSpec" @click="handleSaveEmbeddingSpec">{{ embeddingSpecForm.isEdit ? '更新嵌入规格' : '创建嵌入规格' }}</n-button>
              </n-space>
            </n-form>
          </n-space>
        </n-tab-pane>

        <n-tab-pane name="chunking" tab="分段规格 (ChunkingSpec)">
          <n-space vertical :size="14">
            <n-list size="small" bordered style="max-height: 220px; overflow-y: auto;">
              <n-list-item v-for="cs in chunkingSpecs" :key="cs.id">
                <n-space justify="space-between" align="center" style="width: 100%;">
                  <div>
                    <strong>{{ cs.displayName || cs.id }}</strong>
                    <n-tag v-if="cs.isBuiltin" size="tiny" type="info" style="margin-left: 6px;">内置</n-tag>
                    <n-tag v-if="cs.referencedKbCount > 0" size="tiny" type="success" style="margin-left: 4px;">引用 {{ cs.referencedKbCount }}</n-tag>
                    <n-text depth="3" style="margin-left: 8px; font-size: 12px;">{{ formatChunkingSpecSummary(cs) }}</n-text>
                  </div>
                    <n-tag size="tiny" type="info" style="margin-left: 6px;">{{ cs.mode }} / {{ cs.strategyType }}</n-tag>
                    <n-text depth="3" style="font-size: 12px; margin-left: 6px;">{{ cs.minTokens }}~{{ cs.maxTokens }} tokens (overlap {{ cs.overlapTokens }})</n-text>
                  </div>
                  <n-space size="small">
                    <n-button size="tiny" secondary @click="editChunkingSpec(cs)">编辑</n-button>
                    <n-popconfirm @positive-click="handleDeleteChunkingSpec(cs.id)">
                      <template #trigger>
                        <n-button size="tiny" type="error" secondary>删除</n-button>
                      </template>
                      确定删除分段规格 {{ cs.id }} 吗？
                    </n-popconfirm>
                  </n-space>
                </n-space>
              </n-list-item>
            </n-list>
            <n-divider style="margin: 4px 0">{{ chunkingSpecForm.isEdit ? '编辑分段规格: ' + chunkingSpecForm.id : '新建分段规格' }}</n-divider>
            <n-form label-placement="left" label-width="110" size="small">
              <n-space style="flex-wrap: wrap;" :size="10">
                <n-form-item label="规格 ID"><n-input v-model:value="chunkingSpecForm.id" :disabled="chunkingSpecForm.isEdit" placeholder="留空自动生成" style="width: 170px" /></n-form-item>
                <n-form-item label="模式"><n-input v-model:value="chunkingSpecForm.mode" placeholder="Adaptive / Fixed" style="width: 140px" /></n-form-item>
                <n-form-item label="策略" required><n-input v-model:value="chunkingSpecForm.strategyType" placeholder="Balanced / Code / Legal" style="width: 160px" /></n-form-item>
                <n-form-item label="等级"><n-input v-model:value="chunkingSpecForm.adaptiveLevel" placeholder="Level1~Level3" style="width: 130px" /></n-form-item>
              </n-space>
              <n-space style="flex-wrap: wrap;" :size="10">
                <n-form-item label="MaxTokens"><n-input-number v-model:value="chunkingSpecForm.maxTokens" :min="64" :max="8192" style="width: 115px" /></n-form-item>
                <n-form-item label="MinTokens"><n-input-number v-model:value="chunkingSpecForm.minTokens" :min="10" :max="4096" style="width: 115px" /></n-form-item>
                <n-form-item label="Overlap"><n-input-number v-model:value="chunkingSpecForm.overlapTokens" :min="0" :max="1024" style="width: 115px" /></n-form-item>
                <n-form-item label="保护结构">
                  <n-space>
                    <n-switch v-model:value="chunkingSpecForm.preserveCodeBlocks" /><span style="font-size:12px">代码块</span>
                    <n-switch v-model:value="chunkingSpecForm.preserveTables" /><span style="font-size:12px">表格</span>
                    <n-switch v-model:value="chunkingSpecForm.preserveHeadings" /><span style="font-size:12px">标题</span>
                  </n-space>
                </n-form-item>
              </n-space>
              <n-space justify="end">
                <n-button size="small" @click="resetChunkingSpecForm">重置</n-button>
                <n-button size="small" type="primary" :loading="savingSpec" @click="handleSaveChunkingSpec">{{ chunkingSpecForm.isEdit ? '更新分段规格' : '创建分段规格' }}</n-button>
              </n-space>
            </n-form>
          </n-space>
        </n-tab-pane>
      </n-tabs>
    </n-modal>

    <!-- 挂载漂移对账与关联事件审计模态框 -->
    <n-modal v-model:show="showAuditModal" preset="card" title="挂载漂移对账 & 关联事件审计" style="width: 860px; max-width: 95vw;">
      <n-spin :show="auditLoading">
        <n-space vertical :size="14">
          <n-space justify="space-between" align="center" style="flex-wrap: wrap;">
            <n-button type="primary" size="small" :loading="reconciling" @click="runReconcileNow">立即执行挂载对账扫描 (Reconcile)</n-button>
            <n-space v-if="reconcileReport" size="small">
              <n-tag size="small" type="info">库 {{ reconcileReport.knowledgeBaseCount }} / 连接器 {{ reconcileReport.connectorCount }} / 源 {{ reconcileReport.sourceCount }}</n-tag>
              <n-tag size="small" :type="reconcileReport.orphanedCount > 0 ? 'error' : 'success'">孤儿: {{ reconcileReport.orphanedCount }}</n-tag>
              <n-tag size="small" :type="reconcileReport.driftedCount > 0 ? 'warning' : 'success'">漂移: {{ reconcileReport.driftedCount }}</n-tag>
              <n-tag size="small" :type="reconcileReport.unlinkedCount > 0 ? 'warning' : 'default'">未关联源: {{ reconcileReport.unlinkedCount }}</n-tag>
            </n-space>
          </n-space>
          <n-alert v-if="reconcileReport && (!reconcileReport.issues || reconcileReport.issues.length === 0)" type="success">
            全部知识库连接器与数据源挂载状态完全一致，无孤儿或漂移项。
          </n-alert>
          <n-list v-else-if="reconcileReport?.issues?.length" size="small" bordered>
            <n-list-item v-for="(issue, idx) in reconcileReport.issues" :key="idx">
              <n-space vertical :size="6" style="width: 100%;">
                <n-space justify="space-between" align="center">
                  <n-space align="center">
                    <n-tag size="tiny" :type="issue.kind === 'Orphaned' ? 'error' : 'warning'">{{ issue.kind }}</n-tag>
                    <code>{{ issue.path }}</code>
                  </n-space>
                  <n-space v-if="issue.connectorId" size="small">
                    <n-popconfirm @positive-click="handleCleanupOrphanIssue(issue, false)">
                      <template #trigger>
                        <n-button size="tiny" type="error" secondary>清理连接器</n-button>
                      </template>
                      仅移除孤儿连接器记录（保留已索引语料）；确定执行吗？
                    </n-popconfirm>
                  </n-space>
                </n-space>
                <div style="font-size: 12px; opacity: 0.8;">{{ issue.message }}</div>
                <n-space v-if="issue.connectorId" align="center" size="small">
                  <n-input v-model:value="rebindDrafts[issue.connectorId]" size="tiny" placeholder="输入新目录路径以重绑" style="width: 280px" />
                  <n-button size="tiny" type="primary" secondary @click="handleRebindIssue(issue)">确认重绑</n-button>
                  <n-button v-for="cand in (issue.rebindCandidates || [])" :key="cand" size="tiny" secondary @click="handleRebindIssue(issue, cand)">候选: {{ cand }}</n-button>
                </n-space>
              </n-space>
            </n-list-item>
          </n-list>

          <n-divider style="margin: 4px 0">最近源关联事件流 (Link Events · {{ linkEvents.length }})</n-divider>
          <n-empty v-if="!linkEvents.length" description="暂无最近源关联事件" />
          <n-list v-else size="small" bordered style="max-height: 220px; overflow-y: auto;">
            <n-list-item v-for="(ev, idx) in linkEvents" :key="idx">
              <n-space justify="space-between" align="center" style="width: 100%; font-size: 12px;">
                <n-space align="center">
                  <n-tag size="tiny" type="info">{{ ev.kind }}</n-tag>
                  <code>{{ ev.path }}</code>
                  <span v-if="ev.detail" style="opacity: 0.75;">({{ ev.detail }})</span>
                </n-space>
                <n-text depth="3">{{ ev.occurredAtUtc }}</n-text>
              </n-space>
            </n-list-item>
          </n-list>
        </n-space>
      </n-spin>
    </n-modal>

    <!-- 知识库作业列表与历史清理模态框 -->
    <n-modal v-model:show="showKbJobsModal" preset="card" title="知识库后台作业与历史维护" style="width: 820px; max-width: 95vw;">
      <n-spin :show="kbJobsLoading">
        <n-space vertical :size="12">
          <n-space justify="space-between" align="center" style="flex-wrap: wrap;">
            <n-button size="small" secondary @click="loadKbJobsModal">刷新作业</n-button>
            <n-space size="small">
              <n-button size="small" type="warning" secondary @click="handlePruneKbJobs(7)">清理 7 天前历史</n-button>
              <n-popconfirm @positive-click="handlePruneKbJobs(null)">
                <template #trigger>
                  <n-button size="small" type="error" secondary>清理全部已完结历史</n-button>
                </template>
                确定清理全部已完结的历史作业记录吗？
              </n-popconfirm>
            </n-space>
          </n-space>
          <n-divider style="margin: 4px 0">进行中作业 ({{ kbActiveJobs.length }})</n-divider>
          <n-empty v-if="!kbActiveJobs.length" description="暂无运行中的知识库作业" />
          <n-list v-else size="small" bordered>
            <n-list-item v-for="j in kbActiveJobs" :key="j.id">
              <n-space justify="space-between" align="center" style="width: 100%;">
                <div>
                  <n-tag size="tiny" type="warning">{{ j.status }}</n-tag>
                  <strong style="margin-left: 6px;">{{ j.jobType || j.id }}</strong>
                  <span style="font-size: 12px; opacity: 0.75; margin-left: 6px;">KB: {{ j.knowledgeBaseId }} | {{ j.processedUnits || 0 }}/{{ j.totalUnits || 0 }}</span>
                </div>
                <n-button size="tiny" type="error" secondary @click="handleCancelKbJob(j.id)">取消</n-button>
              </n-space>
            </n-list-item>
          </n-list>

          <n-divider style="margin: 4px 0">历史作业 ({{ kbHistoryJobs.length }})</n-divider>
          <n-empty v-if="!kbHistoryJobs.length" description="暂无历史作业记录" />
          <n-list v-else size="small" bordered style="max-height: 240px; overflow-y: auto;">
            <n-list-item v-for="j in kbHistoryJobs" :key="j.id">
              <n-space justify="space-between" align="center" style="width: 100%;">
                <div>
                  <n-tag size="tiny" :type="j.status === 'Succeeded' ? 'success' : (j.status === 'Failed' ? 'error' : 'default')">{{ j.status }}</n-tag>
                  <strong style="margin-left: 6px;">{{ j.jobType || j.id }}</strong>
                  <span style="font-size: 12px; opacity: 0.75; margin-left: 6px;">KB: {{ j.knowledgeBaseId }} | {{ j.processedUnits || 0 }}/{{ j.totalUnits || 0 }}</span>
                </div>
                <n-button size="tiny" quaternary type="error" @click="handleDeleteKbJob(j.id)">删除</n-button>
              </n-space>
            </n-list-item>
          </n-list>
        </n-space>
      </n-spin>
    </n-modal>

  </n-space>
`;

export default component;
