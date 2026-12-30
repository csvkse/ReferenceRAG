import { defineComponent as _defineComponent } from 'vue';
import { ref, computed, onMounted, onActivated, onDeactivated, onUnmounted, watch } from 'vue';
import { useRouter } from 'vue-router';
import { useMessage } from 'naive-ui';
import { SearchOutline, ArrowDownOutline, OpenOutline, CloseOutline, RefreshOutline, GitMergeOutline, CubeOutline, LayersOutline, OptionsOutline, BookOutline } from '@vicons/ionicons5';
import { aiQueryApi, sourcesApi, pathsApi, knowledgeBasesApi, knowledgeBaseSearchApi } from '/app/api/index.js';
import { loadKbSpecMap, kbOptionLabel } from '/shared/kb-label.js';
import { enableLexicalSearchTemplate, knowledgeBaseRequest, knowledgeBaseResponse, knowledgeBaseIndexSummary, recallChannelLabel } from '/app/views/lexical-search-template.js';
import { SearchHitAdapter } from '/app/services/reader/SearchHitAdapter.js';
import TimingWaterfall from '/app/components/TimingWaterfall.js';
const component = /*@__PURE__*/ _defineComponent({
    ...{ name: 'Search' },
    __name: 'Search',
    components: { TimingWaterfall },
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const message = useMessage();
        const searchQuery = ref('');
        const loading = ref(false);
        const searched = ref(false);
        const searchError = ref('');
        const errorChain = ref(null);
        const describeScore = trace => {
            const labels = {
                lexical: '词法原始分', lexicalRank: '跳内排名', hop: '召回跳数',
                vector: '向量相似度', vectorRank: '向量排名',
                lexicalContribution: '词法加权贡献', vectorContribution: '向量加权贡献',
                rrfRank: '库内排名', rrfWeight: 'RRF 权重', rrfContribution: 'RRF 贡献'
            };
            return Object.entries(trace || {}).filter(([, v]) => v != null).map(([k, v]) =>
                (labels[k[0].toLowerCase() + k.slice(1)] || k) + ' ' +
                (typeof v === 'number' ? +v.toPrecision(6) : v)).join(' · ');
        };
        const showAdvanced = ref(false);
        const searchResponse = ref(null);
        const sources = ref([]);
        const paths = ref([]);
        const selectedPaths = ref([]);
        const pathsLoading = ref(false);
        const searchStatus = ref(null);
        const statusLoading = ref(false);
        const statusError = ref(false);
        let statusRequest = null;
        let searchRequest = null;
        const knowledgeBases = ref([]);
        let knowledgeBasesResolved = false;
        const selectedKbIds = ref([]);
        const indexSummary = computed(() => knowledgeBaseIndexSummary(searchStatus.value, selectedKbIds.value));
        const documentName = ref('');
        const documentNameMatch = ref('contains');
        const documentNameModes = [
            { label: '包含', value: 'contains' },
            { label: '精确', value: 'exact' },
            { label: '前缀', value: 'prefix' }
        ];
        const documentOptions = ref([]);
        const selectedDocumentIds = ref([]);
        const documentsLoading = ref(false);
        const documentLookupError = ref('');
        const documentLookupStatus = ref('');
        let documentLookupRevision = 0;
        const resetDocumentLookup = () => {
            documentLookupRevision++;
            documentName.value = '';
            documentOptions.value = [];
            selectedDocumentIds.value = [];
            documentsLoading.value = false;
            documentLookupStatus.value = '';
            documentLookupError.value = '';
        };
        const findDocuments = async () => {
            const name = documentName.value.trim();
            if (selectedKbIds.value.length !== 1 || !name || documentsLoading.value) return;
            const [kbId] = selectedKbIds.value;
            const revision = ++documentLookupRevision;
            const isCurrent = () => revision === documentLookupRevision && selectedKbIds.value.length === 1 && selectedKbIds.value[0] === kbId;
            documentsLoading.value = true;
            documentLookupStatus.value = '';
            documentLookupError.value = '';
            try {
                const { data } = await knowledgeBasesApi.getDocuments(kbId, { name, nameMatch: documentNameMatch.value, pageSize: 50 });
                if (!isCurrent()) return;
                const options = new Map(documentOptions.value.filter(item => selectedDocumentIds.value.includes(item.value)).map(item => [item.value, item]));
                for (const doc of data.items) {
                    options.set(doc.id, {
                        value: doc.id,
                        label: `${doc.title && doc.title !== doc.sourceKey ? `${doc.title} · ` : ''}${doc.sourceKey} · ${doc.connectorId} · v${doc.documentVersion}`
                    });
                }
                documentOptions.value = [...options.values()];
                documentLookupStatus.value = data.total ? `找到 ${data.total} 个文件，显示 ${data.items.length} 个候选` : '未找到匹配的文件';
            } catch (e) {
                if (isCurrent()) documentLookupError.value = e.response?.data?.message || '文件查找失败';
            } finally {
                if (isCurrent()) documentsLoading.value = false;
            }
        };
        const kbSpecMap = ref({});
        const kbOptions = computed(() => knowledgeBases.value.map(kb => ({
            label: kbOptionLabel(kb, kbSpecMap.value),
            value: kb.id
        })));
        const loadKnowledgeBases = async () => {
            try {
                const [res, specs] = await Promise.all([
                    knowledgeBasesApi.getAll(),
                    loadKbSpecMap()
                ]);
                knowledgeBases.value = res.data || [];
                knowledgeBasesResolved = true;
                kbSpecMap.value = specs;
            } catch (e) {
                console.warn('Failed to load knowledge bases in search:', e);
            }
        };
        // Mode default configurations - keep UI small and let backend fill the rest
        const modeDefaults = {
            Quick: { topK: 5, enableRerank: false },
            Standard: { topK: 10, enableRerank: null },
            Deep: { topK: 20, enableRerank: true },
            Lexical: { topK: 10, enableRerank: false },
            Hybrid: { topK: 15, enableRerank: null },
            HybridRerank: { topK: 10, enableRerank: true }
        };
        // Default options for reset
        const defaultOptions = {
            mode: 'HybridRerank',
            topK: 10,
            enableRerank: true,
            sources: [],
            folders: []
        };
        const searchOptions = ref({ ...defaultOptions });
        // Watch mode changes and update defaults
        watch(() => searchOptions.value.mode, (newMode) => {
            const defaults = modeDefaults[newMode];
            searchOptions.value.topK = defaults.topK;
            searchOptions.value.enableRerank = defaults.enableRerank;
        });
        // Check if current options are default
        const isDefaultOptions = computed(() => {
            return (searchOptions.value.mode === defaultOptions.mode &&
                searchOptions.value.topK === defaultOptions.topK &&
                searchOptions.value.enableRerank === defaultOptions.enableRerank &&
                searchOptions.value.sources.length === 0 &&
                searchOptions.value.folders.length === 0);
        });
        const sourceOptions = computed(() => sources.value.filter(s => s.enabled !== false).map(s => ({ label: s.name, value: s.name })));
        // 将路径数据转换为树形结构供 n-tree 使用
        const pathTreeData = computed(() => {
            return paths.value.map(source => ({
                key: `source:${source.name}`,
                label: source.name,
                children: source.folders.map(folder => ({
                    key: `folder:${folder}`,
                    label: folder
                }))
            }));
        });
        // 将选中的路径 key 转换为 folder 路径（包括直接选中的数据源及其子目录）
        const selectedPathFolders = computed(() => {
            const result = new Set();
            for (const key of selectedPaths.value) {
                if (key.startsWith('folder:')) {
                    result.add(key.replace('folder:', ''));
                } else if (key.startsWith('source:')) {
                    const sourceName = key.replace('source:', '');
                    const source = paths.value.find(s => s.name === sourceName);
                    if (source?.rootPath) {
                        result.add(source.rootPath);
                    }
                    if (source?.folders?.length) {
                        source.folders.forEach(f => result.add(f));
                    }
                }
            }
            return Array.from(result);
        });
        // n-tree 选中变化时处理
        const handlePathSelect = (keys) => {
            selectedPaths.value = keys;
            searchOptions.value.folders = selectedPathFolders.value;
        };
        const showDrilldown = ref(false);
        const drilldownLoading = ref(false);
        const drilldownResponse = ref(null);
        const phaseItems = (p) => [
            { label: '模型加载', ms: p.modelLoadMs, cold: true },
            { label: '嵌入', ms: p.embedMs },
            { label: 'BM25', ms: p.bm25Ms },
            { label: '向量', ms: p.vectorMs },
            { label: '混合融合', ms: p.hybridMs },
            { label: '标题', ms: p.titleMs },
            { label: '图扩展', ms: p.graphMs },
            { label: '重排', ms: p.rerankMs },
        ];
        const hasAnyPhase = (p) => (p.modelLoadMs || 0) > 0 || (p.embedMs || 0) > 0 || (p.bm25Ms || 0) > 0 || (p.titleMs || 0) > 0 || (p.vectorMs || 0) > 0 || (p.hybridMs || 0) > 0 || (p.graphMs || 0) > 0 || (p.rerankMs || 0) > 0;
        const getScoreType = (score) => {
            if (score >= 0.8)
                return 'success';
            if (score >= 0.5)
                return 'warning';
            return 'error';
        };
        const formatScore = (chunk) => {
            if (!Number.isFinite(chunk?.score)) return '';
            if (chunk.scoreKind === 'RRF' || chunk.scoreKind === 3) return chunk.score.toPrecision(3);
            if (chunk.scoreKind === 'BM25' || chunk.scoreKind === 2 || chunk.score > 1.0) {
                return chunk.score.toFixed(2);
            }
            return `${(chunk.score * 100).toFixed(1)}%`;
        };
        const getScoreKindBadge = (scoreKind) => {
            if (!scoreKind && scoreKind !== 0) return null;
            if (scoreKind === 'BM25' || scoreKind === 2) return { text: 'BM25F', type: 'primary', title: 'BM25F 多列词法加权' };
            if (scoreKind === 'Cosine' || scoreKind === 0) return { text: 'SIMD 向量', type: 'info', title: '硬件 SIMD 密集向量检索' };
            if (scoreKind === 'RRF' || scoreKind === 3) return { text: 'Z-Score 融合', type: 'warning', title: '自适应跨模态融合 (Z-Score)' };
            if (scoreKind === 'Rerank' || scoreKind === 4) return { text: '深度重排', type: 'success', title: '交叉编码器语义深度重排' };
            return { text: String(scoreKind), type: 'default', title: '匹配打分' };
        };
        const truncateContent = (content, maxLen = 300) => {
            if (!content)
                return '';
            return content.length > maxLen ? content.substring(0, maxLen) + '...' : content;
        };
        const getStrategyDisplayName = (name) => {
            if (!name)
                return '默认策略';
            switch (name) {
                case 'HybridRerank':
                case 'HybridRerankSearchStrategy': return '混合多路重排 (BM25 + 向量 + 重排)';
                case 'Hybrid':
                case 'HybridSearchStrategy': return '双路混合融合 (BM25 + 向量)';
                case 'Standard':
                case 'StandardSearchStrategy': return '标准向量检索 (Dense)';
                case 'Quick':
                case 'QuickSearchStrategy': return '快速检索 (Fast)';
                case 'Deep':
                case 'DeepSearchStrategy': return '深度混合重排 (Deep BM25 + 向量 + 重排)';
                case 'Lexical': return '本地词法检索';
                default: return name;
            }
        };
        const getStepTagType = (phase) => {
            switch (phase) {
                case 'QueryPrepared': return 'info';
                case 'ParallelRetrieving': return 'primary';
                case 'HybridFusing': return 'warning';
                case 'GraphExpanding': return 'default';
                case 'Reranking': return 'success';
                case 'AssemblingResults': return 'info';
                case 'Completed': return 'success';
                default: return 'default';
            }
        };
        const displayChunks = computed(() => {
            if (!searchResponse.value?.chunks)
                return [];
            return searchResponse.value.chunks.filter(c => {
                if (c.content) {
                    const text = c.content.trim();
                    if (/^={3,}\s*(?:\(\d+(?:-\d+)?\))?\s*={3,}$/.test(text))
                        return false;
                    if (/^[-*#~=]{3,}$/.test(text))
                        return false;
                }
                return true;
            });
        });
        // Handle Enter key: Shift+Enter for newline, Enter for search
        const handleKeyDown = (e) => {
            if (e.shiftKey) {
                return;
            }
            e.preventDefault();
            handleSearch();
        };
        // Clear search query
        const handleClearQuery = () => {
            searchQuery.value = '';
        };
        const cancelSearch = () => {
            searchRequest?.abort();
            searchRequest = null;
            loading.value = false;
        };
        // Reset all search options to default
        const handleReset = () => {
            cancelSearch();
            searchOptions.value = { ...defaultOptions };
            if (searchStatus.value?.embeddingEnabled === false)
                searchOptions.value.mode = 'Lexical';
            selectedPaths.value = [];
            selectedKbIds.value = [];
            resetDocumentLookup();
            searchQuery.value = '';
            searchResponse.value = null;
            searched.value = false;
            searchError.value = '';
        };
        const handleSearch = async () => {
            if (!searchQuery.value.trim() || loading.value)
                return;
            const controller = new AbortController();
            searchRequest = controller;
            const requestConfig = { signal: controller.signal };
            const mode = searchOptions.value.mode;
            loading.value = true;
            searched.value = true;
            searchError.value = '';
            try {
                if (!knowledgeBasesResolved || selectedKbIds.value.length || knowledgeBases.value.length > 0) {
                    const effectiveFolders = new Set(searchOptions.value.folders);
                    if (searchOptions.value.sources.length > 0) {
                        for (const sName of searchOptions.value.sources) {
                            const found = paths.value.find(p => p.name === sName);
                            if (found?.rootPath) effectiveFolders.add(found.rootPath);
                            if (found?.folders?.length) found.folders.forEach(f => effectiveFolders.add(f));
                        }
                    }
                    const folderList = Array.from(effectiveFolders);
                    const response = await knowledgeBaseSearchApi.search(knowledgeBaseRequest(
                        searchQuery.value, selectedKbIds.value, searchOptions.value.topK, mode,
                        folderList, selectedDocumentIds.value), requestConfig);
                    if (searchRequest !== controller) return;
                    searchResponse.value = knowledgeBaseResponse(response.data, mode);
                    const failed = response.data.failedKnowledgeBaseIds ?? [];
                    if (failed.length)
                        message?.warning?.(`知识库检索失败：${failed.map(id => knowledgeBases.value.find(kb => kb.id === id)?.name || id).join('、')}`);
                    if (response.data.degradationReason)
                        message?.warning?.(response.data.degradationReason);
                    return;
                }
                const response = await aiQueryApi.query({
                    query: searchQuery.value,
                    mode,
                    topK: searchOptions.value.topK,
                    enableRerank: searchOptions.value.enableRerank,
                    sources: searchOptions.value.sources.length > 0 ? searchOptions.value.sources : undefined,
                    filters: searchOptions.value.folders.length > 0 ? { folders: searchOptions.value.folders } : undefined
                }, requestConfig);
                if (searchRequest !== controller) return;
                searchResponse.value = response.data;
                if (response.data?.stats?.isDegraded) {
                    message?.warning?.(`⚡ 向量模型暂时不可用，已自动平滑降级至本地极速词法检索 (${response.data.stats.degradeReason || '模型未就绪'})`, { duration: 6000 });
                }
            }
            catch (error) {
                if (searchRequest !== controller) return;
                console.error('Search failed:', error);
                searchResponse.value = null;
                const msg = error?.response?.data?.message || error?.response?.data?.error || error?.error || error?.message || '搜索请求执行失败，请查看服务端日志';
                errorChain.value = error?.response?.data?.timingChain || null;
                searchError.value = msg;
                message?.error?.(`搜索失败: ${msg}`);
            }
            finally {
                if (searchRequest === controller) {
                    searchRequest = null;
                    loading.value = false;
                }
            }
        };
        const handleJumpToReader = (chunk) => {
            const navTarget = SearchHitAdapter.fromRagChunk(chunk, searchQuery.value);
            const routeLoc = SearchHitAdapter.toRouteLocation(navTarget);
            router.push(routeLoc);
        };
        const handleDrilldown = async (chunk) => {
            showDrilldown.value = true;
            drilldownLoading.value = true;
            drilldownResponse.value = null;
            try {
                if (chunk.citationRef) {
                    const { data } = await knowledgeBaseSearchApi.readEvidence({ citations: [chunk.citationRef] });
                    const evidence = data.items?.[0];
                    if (evidence?.status !== 'ok') {
                        drilldownResponse.value = { error: evidence?.status === 'stale_reference'
                            ? '文档版本已变化，请重新搜索。' : '当前证据已不可用。' };
                        return;
                    }
                    drilldownResponse.value = {
                        fullContext: evidence.text,
                        evidenceLabel: `${evidence.sourceKey || chunk.filePath} · 第 ${evidence.startLine}–${evidence.endLine} 行`
                    };
                    return;
                }
                const response = await aiQueryApi.drilldown({
                    query: searchQuery.value,
                    refIds: [chunk.refId || ''],
                    mode: searchResponse.value?.mode,
                    sources: searchOptions.value.sources.length > 0 ? searchOptions.value.sources : undefined
                });
                drilldownResponse.value = response.data;
            }
            catch (error) {
                console.error('Drilldown failed:', error);
                drilldownResponse.value = { error: error.response?.data?.message || '证据读取失败' };
            }
            finally {
                drilldownLoading.value = false;
            }
        };
        const loadSources = async () => {
            try {
                const response = await sourcesApi.getAll();
                sources.value = response.data;
            }
            catch (error) {
                console.error('Failed to load sources:', error);
            }
        };
        const loadPaths = async () => {
            pathsLoading.value = true;
            try {
                const response = await knowledgeBasesApi.getBatchPaths(selectedKbIds.value);
                if (response.data?.sources && response.data.sources.length > 0) {
                    paths.value = response.data.sources;
                    sources.value = response.data.sources.map(s => ({ name: s.name, enabled: true }));
                } else {
                    const [pathsRes, sourcesRes] = await Promise.all([
                        pathsApi.getPaths(),
                        sourcesApi.getAll().catch(() => ({ data: [] }))
                    ]);
                    paths.value = pathsRes.data?.sources || [];
                    sources.value = sourcesRes.data || [];
                }
            }
            catch (error) {
                console.error('Failed to load paths:', error);
                try {
                    const [pathsRes, sourcesRes] = await Promise.all([
                        pathsApi.getPaths(),
                        sourcesApi.getAll().catch(() => ({ data: [] }))
                    ]);
                    paths.value = pathsRes.data?.sources || [];
                    sources.value = sourcesRes.data || [];
                } catch (e) {
                    console.error('Fallback load paths failed:', e);
                }
            }
            finally {
                pathsLoading.value = false;
            }
        };
        watch(() => selectedKbIds.value, async () => {
            cancelSearch();
            resetDocumentLookup();
            selectedPaths.value = [];
            searchOptions.value.folders = [];
            searchOptions.value.sources = [];
            await loadPaths();
        }, { deep: true });
        const answerLoading = ref(false);
        const answerResponse = ref(null);
        const answerError = ref('');

        const handleGroundedAnswer = async () => {
            if (!searchQuery.value.trim()) return;
            answerLoading.value = true;
            answerError.value = '';
            answerResponse.value = null;
            try {
                const mode = (searchOptions.value.mode || '').toLowerCase() === 'lexical' ? 'lexical' : 'auto';
                const payload = {
                    question: searchQuery.value.trim(),
                    mode,
                    topK: searchOptions.value.topK || 5,
                    allowDegrade: true
                };
                if (selectedKbIds.value.length > 0) {
                    payload.knowledgeBaseIds = [...selectedKbIds.value];
                }
                const res = await knowledgeBaseSearchApi.answer(payload);
                answerResponse.value = res.data;
            } catch (error) {
                answerError.value = error?.response?.data?.message || error?.response?.data?.error || error?.message || '有据问答执行失败';
                message?.error?.(answerError.value);
            } finally {
                answerLoading.value = false;
            }
        };

        const handleReadAnswerCitation = async (cite) => {
            if (!cite?.citationRef) return;
            await handleDrilldown({ citationRef: cite.citationRef, filePath: cite.sourceKey });
        };

        const loadSearchStatus = async () => {
            if (statusRequest) return;
            const controller = new AbortController();
            statusRequest = controller;
            statusLoading.value = true;
            statusError.value = false;
            try {
                const response = await knowledgeBaseSearchApi.getStatus({ signal: controller.signal });
                if (statusRequest !== controller) return;
                searchStatus.value = response.data;
                if (!searched.value && searchOptions.value.mode === defaultOptions.mode &&
                    response.data?.embeddingEnabled === false)
                    searchOptions.value.mode = 'Lexical';
            } catch {
                if (statusRequest === controller) statusError.value = true;
            } finally {
                if (statusRequest === controller) {
                    statusRequest = null;
                    statusLoading.value = false;
                }
            }
        };
        const cancelSearchStatus = () => {
            statusRequest?.abort();
            statusRequest = null;
            statusLoading.value = false;
        };
        onMounted(() => {
            loadSources();
            loadPaths();
            loadSearchStatus();
            loadKnowledgeBases();
        });
        onActivated(() => {
            loadSources();
            loadPaths();
            loadSearchStatus();
            loadKnowledgeBases();
        });
        const cancelPendingRequests = () => {
            cancelSearchStatus();
            cancelSearch();
        };
        onDeactivated(cancelPendingRequests);
        onUnmounted(cancelPendingRequests);
        const __returned__ = { documentName, documentNameMatch, documentNameModes, documentOptions, selectedDocumentIds,
            documentsLoading, documentLookupError, documentLookupStatus, findDocuments,
            answerLoading, answerResponse, answerError, indexSummary, statusLoading, statusError, recallChannelLabel,
            CubeOutline, GitMergeOutline, LayersOutline, handleGroundedAnswer, handleReadAnswerCitation,
            searchQuery, loading, searched, searchError, errorChain, describeScore, showAdvanced, searchResponse, sources, paths, selectedPaths, pathsLoading, searchStatus, modeDefaults, defaultOptions, searchOptions, isDefaultOptions, sourceOptions, pathTreeData, selectedPathFolders, handlePathSelect, showDrilldown, drilldownLoading, drilldownResponse, phaseItems, hasAnyPhase, getScoreType, truncateContent, handleKeyDown, handleClearQuery, handleReset, handleSearch, handleJumpToReader, handleDrilldown, loadSources, loadPaths, loadSearchStatus, getStrategyDisplayName, getStepTagType, displayChunks, knowledgeBases, selectedKbIds, kbSpecMap, kbOptions, loadKnowledgeBases, formatScore, getScoreKindBadge, get SearchOutline() { return SearchOutline; }, get ArrowDownOutline() { return ArrowDownOutline; }, get OpenOutline() { return OpenOutline; }, get CloseOutline() { return CloseOutline; }, get RefreshOutline() { return RefreshOutline; }, get OptionsOutline() { return OptionsOutline; }, get BookOutline() { return BookOutline; }, get TimingWaterfall() { return TimingWaterfall; } };
        return __returned__;
    }
});

component.template = "\n  <n-space vertical :size=\"20\">\n\n    <!-- Model & Index Status -->\n    <n-card size=\"small\">\n      <n-text v-if=\"statusLoading\" depth=\"3\" role=\"status\">正在读取知识库状态…</n-text>\n      <n-text v-else-if=\"statusError || !indexSummary\" type=\"warning\" role=\"status\">知识库状态不可用</n-text>\n      <n-space v-else align=\"center\" justify=\"space-between\" role=\"status\">\n        <n-space align=\"center\" :size=\"[24, 10]\" style=\"max-width: 100%\">\n          <n-space align=\"center\" :size=\"8\" :wrap=\"false\">\n            <n-icon :component=\"CubeOutline\" size=\"18\" aria-hidden=\"true\" />\n            <n-text>嵌入模型</n-text>\n            <n-tag v-if=\"indexSummary.binding\" size=\"small\" round type=\"success\" :title=\"indexSummary.binding\">\n              <span style=\"display: block; max-width: min(240px, 44vw); overflow: hidden; text-overflow: ellipsis; white-space: nowrap\">{{ indexSummary.binding }}</span>\n            </n-tag>\n            <n-tag v-else size=\"small\" round :type=\"indexSummary.incomplete ? 'default' : 'warning'\">\n              {{ indexSummary.incomplete ? '未知' : '未配置' }}\n            </n-tag>\n          </n-space>\n          <n-space align=\"center\" :size=\"8\" :wrap=\"false\">\n            <n-icon :component=\"GitMergeOutline\" size=\"18\" aria-hidden=\"true\" />\n            <n-text>重排模型</n-text>\n            <n-tag size=\"small\" round :type=\"indexSummary.rerankEnabled ? 'success' : 'default'\">\n              {{ indexSummary.rerankEnabled === true ? '已配置' : indexSummary.rerankEnabled === false ? '未启用' : '未知' }}\n            </n-tag>\n          </n-space>\n          <n-space align=\"center\" :size=\"8\" :wrap=\"false\">\n            <n-icon :component=\"SearchOutline\" size=\"18\" aria-hidden=\"true\" />\n            <n-text>BM25</n-text>\n            <n-tag v-if=\"!indexSummary.countsAvailable\" size=\"small\" round>未知</n-tag>\n            <n-tag v-else-if=\"indexSummary.lexicalReady\" size=\"small\" round type=\"success\">{{ indexSummary.lexicalReady }} 库就绪</n-tag>\n            <n-tag v-else size=\"small\" round type=\"warning\">{{ indexSummary.lexicalPending ? '待补齐' : '无索引' }}</n-tag>\n          </n-space>\n          <n-space align=\"center\" :size=\"8\" :wrap=\"false\">\n            <n-icon :component=\"LayersOutline\" size=\"18\" aria-hidden=\"true\" />\n            <n-text>向量</n-text>\n            <n-tag v-if=\"!indexSummary.countsAvailable\" size=\"small\" round>未知</n-tag>\n            <n-tag v-else-if=\"indexSummary.vectorTarget\" size=\"small\" round :type=\"indexSummary.vectorized === indexSummary.vectorTarget ? 'success' : 'warning'\">\n              {{ indexSummary.vectorized }} / {{ indexSummary.vectorTarget }} 分块\n            </n-tag>\n            <n-tag v-else size=\"small\" round type=\"warning\">无索引</n-tag>\n          </n-space>\n          <n-tag v-if=\"indexSummary.embeddingEnabled === false\" size=\"small\" round>嵌入已禁用</n-tag>\n          <n-tag v-if=\"indexSummary.lexicalPending && indexSummary.lexicalReady\" type=\"warning\" size=\"small\" round>部分词法索引待补齐</n-tag>\n          <n-tag v-if=\"indexSummary.incomplete\" type=\"warning\" size=\"small\" round>部分状态不可用</n-tag>\n        </n-space>\n        <n-text v-if=\"indexSummary.countsAvailable\" depth=\"3\" style=\"white-space: nowrap\">\n          {{ indexSummary.incomplete ? '已统计 ' : '共 ' }}{{ indexSummary.files }} 个文件\n        </n-text>\n      </n-space>\n    </n-card>\n    <!-- Search Input + Options -->\n    <n-card>\n      <div style=\"display: flex; flex-direction: column; gap: 10px\">\n        <!-- Textarea + Button -->\n        <div style=\"display: flex; align-items: flex-start; gap: 12px\">\n          <n-input\n            v-model:value=\"searchQuery\"\n            type=\"textarea\"\n            placeholder=\"输入搜索内容... (Enter 搜索, Shift+Enter 换行)\"\n            :rows=\"2\"\n            autosize\n            style=\"flex: 1; min-width: 0\"\n            @keydown.enter=\"handleKeyDown\"\n          >\n            <template #suffix>\n              <n-button\n                v-if=\"searchQuery\"\n                text\n                @click=\"handleClearQuery\"\n                style=\"padding: 0 4px\"\n              >\n                <template #icon>\n                  <n-icon :component=\"CloseOutline\" />\n                </template>\n              </n-button>\n            </template>\n          </n-input>\n          <n-button type=\"primary\" :loading=\"loading\" @click=\"handleSearch\" :disabled=\"!searchQuery.trim()\">\n            <template #icon><n-icon :component=\"SearchOutline\" /></template>\n            搜索\n          </n-button>\n          <n-button type=\"info\" secondary :loading=\"answerLoading\" @click=\"handleGroundedAnswer\" :disabled=\"!searchQuery.trim()\">有据问答</n-button>\n        </div>\n\n        <!-- Mode toggle + Advanced -->\n        <div style=\"display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 8px\">\n          <n-radio-group v-model:value=\"searchOptions.mode\" size=\"small\">\n            <n-radio-button value=\"Quick\" label=\"快速\" />\n            <n-radio-button value=\"HybridRerank\" label=\"平衡\" />\n            <n-radio-button value=\"Deep\" label=\"深度\" />\n          </n-radio-group>\n          <n-button text size=\"small\" @click=\"showAdvanced = !showAdvanced\">\n            <template #icon>\n              <n-icon :component=\"OptionsOutline\" />\n            </template>\n            {{ showAdvanced ? '收起' : '高级' }}\n          </n-button>\n        </div>\n\n        <!-- Advanced collapse -->\n        <n-collapse-transition :show=\"showAdvanced\">\n          <n-divider style=\"margin: 0 0 12px\" />\n          <n-grid cols=\"1 s:2 m:3\" responsive=\"screen\" :x-gap=\"20\">\n            <n-gi>\n              <n-form-item label=\"返回数量\">\n                <n-input-number v-model:value=\"searchOptions.topK\" :min=\"1\" :max=\"50\" style=\"width: 100%\" />\n              </n-form-item>\n            </n-gi>\n            <n-gi>\n              <n-form-item label=\"源筛选\">\n                <n-select\n                  v-model:value=\"searchOptions.sources\"\n                  :options=\"sourceOptions\"\n                  multiple\n                  placeholder=\"全部源\"\n                  clearable\n                />\n              </n-form-item>\n            </n-gi>\n            <n-gi>\n              <n-form-item label=\"路径过滤\">\n                <n-tree\n                  v-model:selected-keys=\"selectedPaths\"\n                  :data=\"pathTreeData\"\n                  :loading=\"pathsLoading\"\n                  selectable\n                  multiple\n                  clearable\n                  placeholder=\"全部路径\"\n                  style=\"max-height: 200px; overflow-y: auto\"\n                  @update:selected-keys=\"handlePathSelect\"\n                />\n              </n-form-item>\n            </n-gi>\n          </n-grid>\n          <div style=\"text-align: right; margin-top: -8px\">\n            <n-button text size=\"small\" @click=\"handleReset\" :disabled=\"isDefaultOptions\">\n              <template #icon><n-icon :component=\"RefreshOutline\" /></template>\n              重置为默认\n            </n-button>\n          </div>\n        </n-collapse-transition>\n\n        <n-text depth=\"3\" style=\"font-size: 12px\">Enter 搜索 | Shift+Enter 换行</n-text>\n      </div>\n    </n-card>\n\n\n    <!-- Grounded Q&A (Zero-Token Circuit Breaker) -->\n    <n-card v-if=\"answerResponse || answerError\" title=\"知识库有据问答 (0 Token 熔断防幻觉)\">\n      <template #header-extra v-if=\"answerResponse\">\n        <n-space size=\"small\">\n          <n-tag size=\"small\" :type=\"answerResponse.status === 'answered' ? 'success' : (answerResponse.status === 'no_match' ? 'error' : 'warning')\">\n            {{ answerResponse.status === 'answered' ? '已生成有据回答' : (answerResponse.status === 'no_match' ? '未命中 · 0 Token 短路' : '证据不足 · 0 Token 短路') }}\n          </n-tag>\n          <n-tag v-if=\"answerResponse.completeness\" size=\"small\" type=\"info\">{{ answerResponse.completeness }}</n-tag>\n          <n-tag v-if=\"answerResponse.traceId\" size=\"small\">Trace: {{ answerResponse.traceId }}</n-tag>\n        </n-space>\n      </template>\n      <n-alert v-if=\"answerError\" type=\"error\">{{ answerError }}</n-alert>\n      <n-space v-else-if=\"answerResponse\" vertical :size=\"12\">\n        <pre style=\"white-space: pre-wrap; margin: 0; font-family: inherit; line-height: 1.65;\">{{ answerResponse.answer }}</pre>\n        <div v-if=\"answerResponse.citations && answerResponse.citations.length\">\n          <n-divider style=\"margin: 6px 0\">引用证据链 ({{ answerResponse.citations.length }})</n-divider>\n          <n-space vertical :size=\"6\">\n            <div v-for=\"c in answerResponse.citations\" :key=\"c.shortId + '-' + c.sourceKey + '-' + c.startLine\" style=\"display: flex; align-items: center; justify-content: space-between; gap: 8px; padding: 6px 10px; border-radius: 6px; background: rgba(128,128,128,0.08);\">\n              <n-space align=\"center\" :size=\"8\">\n                <n-tag size=\"tiny\" type=\"primary\">{{ c.shortId }}</n-tag>\n                <n-text>{{ c.sourceKey }}</n-text>\n                <n-text depth=\"3\" style=\"font-size: 12px\">行 {{ c.startLine }}-{{ c.endLine }}</n-text>\n              </n-space>\n              <n-space :size=\"6\">\n                <n-button size=\"tiny\" text type=\"primary\" @click=\"handleReadAnswerCitation(c)\">回读证据</n-button>\n                <n-button size=\"tiny\" text @click=\"handleJumpToReader({ filePath: c.sourceKey, startLine: c.startLine, endLine: c.endLine, citationRef: c.citationRef })\">原位阅读</n-button>\n              </n-space>\n            </div>\n          </n-space>\n        </div>\n      </n-space>\n    </n-card>\n\n    <!-- Search Stats -->\n    <n-card v-if=\"searchResponse\" :title=\"`搜索结果 (${displayChunks.length} 条有效匹配)`\">\n      <template #header-extra>\n        <n-space size=\"small\">\n          <n-tag v-if=\"searchResponse.stats?.isEarlyPruned\" type=\"success\" size=\"small\" round>词法召回早停</n-tag>\n          <n-tag size=\"small\">耗时 {{ searchResponse.stats.durationMs }}ms</n-tag>\n          <n-tag size=\"small\">~{{ searchResponse.stats.estimatedTokens }} tokens</n-tag>\n        </n-space>\n      </template>\n\n      <!-- Pipeline Telemetry & State Machine Board -->\n      <n-card v-if=\"searchResponse.stats.pipelineTelemetry\" size=\"small\" embedded style=\"margin-bottom: 12px; background: rgba(0, 0, 0, 0.02)\">\n        <n-space vertical :size=\"8\">\n          <div style=\"display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 8px\">\n            <n-space align=\"center\" :size=\"8\">\n              <n-icon :component=\"GitMergeOutline\" size=\"16\" />\n              <n-text strong style=\"font-size: 13px\">搜索执行策略:</n-text>\n              <n-tag type=\"primary\" size=\"small\" :bordered=\"false\" round>\n                {{ getStrategyDisplayName(searchResponse.stats.pipelineTelemetry.strategyName) }}\n              </n-tag>\n            </n-space>\n            <n-space align=\"center\" :size=\"12\">\n              <span v-if=\"searchResponse.stats.pipelineTelemetry.embeddingModel\" style=\"font-size: 12px; color: #666\">\n                嵌入: <b>{{ searchResponse.stats.pipelineTelemetry.embeddingModel.modelName }}</b> [{{ searchResponse.stats.pipelineTelemetry.embeddingModel.variant }} / {{ searchResponse.stats.pipelineTelemetry.embeddingModel.device }}]\n              </span>\n              <span v-if=\"searchResponse.stats.pipelineTelemetry.rerankModel\" style=\"font-size: 12px; color: #666\">\n                重排: <b>{{ searchResponse.stats.pipelineTelemetry.rerankModel.modelName }}</b> [{{ searchResponse.stats.pipelineTelemetry.rerankModel.variant }} / {{ searchResponse.stats.pipelineTelemetry.rerankModel.device }}]\n              </span>\n            </n-space>\n          </div>\n\n          <!-- Phase Trace Row (耗时类型明细) -->\n          <div v-if=\"searchResponse.stats.phases && hasAnyPhase(searchResponse.stats.phases)\"\n               style=\"display: flex; align-items: center; gap: 8px; flex-wrap: wrap; margin-top: 2px\">\n            <n-text depth=\"3\" style=\"font-size: 12px; white-space: nowrap\">耗时类型:</n-text>\n            <template v-for=\"p in phaseItems(searchResponse.stats.phases)\" :key=\"p.label\">\n              <n-tag\n                v-if=\"p.ms > 0\"\n                size=\"small\"\n                :type=\"p.cold ? 'warning' : p.ms > 500 ? 'error' : p.ms > 200 ? 'warning' : 'default'\"\n                :bordered=\"false\"\n                round\n              >\n                {{ p.label }} {{ p.ms }}ms\n              </n-tag>\n            </template>\n            <n-tag v-if=\"searchResponse.stats.phases.modelLoadMs > 0\" size=\"small\" type=\"info\" :bordered=\"false\" round>\n              纯检索 {{ Math.max(0, searchResponse.stats.durationMs - searchResponse.stats.phases.modelLoadMs) }}ms\n            </n-tag>\n          </div>\n\n          <!-- State Machine Steps Timeline (状态机流转时序) -->\n          <div v-if=\"searchResponse.stats.pipelineTelemetry.steps && searchResponse.stats.pipelineTelemetry.steps.length > 0\"\n               style=\"display: flex; align-items: center; gap: 6px; flex-wrap: wrap; margin-top: 2px\">\n            <n-text depth=\"3\" style=\"font-size: 12px; white-space: nowrap\">状态机流转:</n-text>\n            <template v-for=\"(step, idx) in searchResponse.stats.pipelineTelemetry.steps\" :key=\"step.phase\">\n              <n-tag size=\"small\" :type=\"getStepTagType(step.phase)\" :bordered=\"false\" round :title=\"step.details || step.phaseName\">\n                {{ step.phaseName || step.phase }} {{ step.durationMs }}ms ({{ step.outputCandidates !== undefined && step.outputCandidates !== null ? step.outputCandidates : (step.inputCandidates || 0) }}条)\n              </n-tag>\n              <span v-if=\"idx < searchResponse.stats.pipelineTelemetry.steps.length - 1\" style=\"color: #999; font-size: 12px\">→</span>\n            </template>\n          </div>\n        </n-space>\n      </n-card>\n\n      <!-- Legacy Phase Trace Row (fallback if pipelineTelemetry not present) -->\n      <div v-else-if=\"searchResponse.stats.phases && hasAnyPhase(searchResponse.stats.phases)\"\n           style=\"display: flex; align-items: center; gap: 8px; margin-bottom: 12px; flex-wrap: wrap\">\n        <n-text depth=\"3\" style=\"font-size: 12px; white-space: nowrap\">耗时类型:</n-text>\n        <template v-for=\"p in phaseItems(searchResponse.stats.phases)\" :key=\"p.label\">\n          <n-tag\n            v-if=\"p.ms > 0\"\n            size=\"small\"\n            :type=\"p.cold ? 'warning' : p.ms > 500 ? 'error' : p.ms > 200 ? 'warning' : 'default'\"\n            :bordered=\"false\"\n            round\n          >\n            {{ p.label }} {{ p.ms }}ms\n          </n-tag>\n        </template>\n        <n-tag v-if=\"searchResponse.stats.phases.modelLoadMs > 0\" size=\"small\" type=\"info\" :bordered=\"false\" round>\n          纯检索 {{ Math.max(0, searchResponse.stats.durationMs - searchResponse.stats.phases.modelLoadMs) }}ms\n        </n-tag>\n      </div>\n\n      <!-- Timing Chain Waterfall (全链路耗时链，无 timingChain 时不渲染) -->\n      <timing-waterfall v-if=\"searchResponse.stats && searchResponse.stats.timingChain\" :chain=\"searchResponse.stats.timingChain\" />\n\n      <!-- Context -->\n      <n-card v-if=\"searchResponse.context\" title=\"组装上下文\" size=\"small\" style=\"margin-bottom: 16px\">\n        <n-input\n          :value=\"searchResponse.context\"\n          type=\"textarea\"\n          :autosize=\"{ minRows: 2, maxRows: 6 }\"\n          readonly\n        />\n      </n-card>\n\n      <!-- Chunk Results -->\n      <n-list>\n        <n-list-item v-for=\"chunk in displayChunks\" :key=\"chunk.refId\">\n          <n-thing>\n            <template #header>\n              <n-space align=\"center\">\n                <n-tag v-if=\"chunk.source\" size=\"small\" :bordered=\"false\" type=\"info\">{{ chunk.source }}</n-tag>\n                <n-text>{{ chunk.title || chunk.filePath }}</n-text>\n                <n-text v-if=\"chunk.headingPath\" depth=\"3\" style=\"font-size: 12px\">/ {{ chunk.headingPath }}</n-text>\n              </n-space>\n            </template>\n            <template #header-extra>\n              <n-space size=\"small\">\n                <n-tag v-if=\"chunk.scoreKind && getScoreKindBadge(chunk.scoreKind)\" :type=\"getScoreKindBadge(chunk.scoreKind).type\" size=\"small\" :bordered=\"false\" round :title=\"getScoreKindBadge(chunk.scoreKind).title\">\n                  {{ getScoreKindBadge(chunk.scoreKind).text }}\n                </n-tag>\n                <n-tag v-if=\"chunk.bm25Score !== undefined\" :type=\"getScoreType(chunk.bm25Score / 15)\" size=\"small\" title=\"BM25关键词分数\">\n                  BM25: {{ chunk.bm25Score.toFixed(1) }}\n                </n-tag>\n                <n-tag :type=\"getScoreType(chunk.score)\" size=\"small\" title=\"融合分数\">\n                  {{ formatScore(chunk) }}\n                </n-tag>\n                <details v-if=\"chunk.scoreTrace\" style=\"font-size:12px;overflow-wrap:anywhere\"><summary style=\"cursor:pointer\">评分明细</summary>{{ describeScore(chunk.scoreTrace) }}</details>\n              </n-space>\n            </template>\n            <template #description>\n              <n-text depth=\"3\" style=\"white-space: pre-wrap; line-height: 1.6; font-size: 13px\">\n                {{ truncateContent(chunk.content || '') }}\n              </n-text>\n              <n-text v-if=\"chunk.startLine > 0\" depth=\"3\" style=\"display: block; margin-top: 4px; font-size: 12px\">\n                行 {{ chunk.startLine }}-{{ chunk.endLine }}\n              </n-text>\n              <n-space style=\"margin-top: 8px\">\n                <n-button v-if=\"chunk.filePath\" text size=\"small\" type=\"primary\" @click=\"handleJumpToReader(chunk)\">\n                  <template #icon><n-icon :component=\"BookOutline\" /></template>\n                  原位阅读 (第 {{ chunk.startLine || 1 }} 行)\n                </n-button>\n                <n-button text size=\"small\" @click=\"handleDrilldown(chunk)\">\n                  <template #icon><n-icon :component=\"ArrowDownOutline\" /></template>\n                  深入查询\n                </n-button>\n                <n-button\n                  v-if=\"chunk.obsidianLink\"\n                  text\n                  size=\"small\"\n                  tag=\"a\"\n                  :href=\"chunk.obsidianLink\"\n                  target=\"_blank\"\n                >\n                  <template #icon><n-icon :component=\"OpenOutline\" /></template>\n                  在 Obsidian 中打开\n                </n-button>\n              </n-space>\n            </template>\n          </n-thing>\n        </n-list-item>\n      </n-list>\n\n      <!-- Related Files -->\n      <template v-if=\"searchResponse.files.length > 0\">\n        <n-divider>相关文件</n-divider>\n        <n-space>\n          <n-tag v-for=\"file in searchResponse.files\" :key=\"file.id\" size=\"small\" round>\n            {{ file.title || file.path }} ({{ file.chunkCount }})\n          </n-tag>\n        </n-space>\n      </template>\n    </n-card>\n\n    <!-- Error State -->\n    <n-card v-if=\"searchError && !loading\" size=\"small\">\n      <n-alert type=\"error\" title=\"搜索失败\" :bordered=\"false\">\n        {{ searchError }}\n      </n-alert>\n      <timing-waterfall v-if=\"errorChain\" :chain=\"errorChain\" />\n    </n-card>\n\n    <!-- Empty State -->\n    <n-card v-else-if=\"searched && !loading && !searchError\">\n      <n-empty description=\"没有找到匹配的结果\" />\n    </n-card>\n\n    <!-- Drilldown Dialog -->\n    <n-modal v-model:show=\"showDrilldown\" preset=\"card\" title=\"深入查询\" style=\"width: min(760px, 95vw)\">\n      <n-spin :show=\"drilldownLoading\">\n        <n-space v-if=\"drilldownResponse\" vertical>\n          <n-card title=\"扩展上下文\" size=\"small\">\n            <n-input\n              :value=\"drilldownResponse.fullContext\"\n              type=\"textarea\"\n              :autosize=\"{ minRows: 3, maxRows: 10 }\"\n              readonly\n            />\n          </n-card>\n          <n-card v-if=\"drilldownResponse.expandedChunks && drilldownResponse.expandedChunks.length > 0\" title=\"扩展片段\" size=\"small\">\n            <n-list>\n              <n-list-item v-for=\"chunk in drilldownResponse.expandedChunks\" :key=\"chunk.refId\">\n                <n-thing>\n                  <template #header>\n                    <n-space align=\"center\">\n                      <n-tag size=\"small\" :type=\"chunk.score >= 0.99 ? 'primary' : 'default'\">\n                        {{ chunk.title || chunk.filePath || '文档片段' }}\n                      </n-tag>\n                      <n-text v-if=\"chunk.headingPath\" depth=\"3\" style=\"font-size: 12px\">/ {{ chunk.headingPath }}</n-text>\n                      <n-text v-if=\"chunk.startLine > 0\" depth=\"3\" style=\"font-size: 12px\">(行 {{ chunk.startLine }}-{{ chunk.endLine }})</n-text>\n                    </n-space>\n                  </template>\n                  <template #header-extra>\n                    <n-space size=\"small\">\n                      <n-tag v-if=\"chunk.score >= 0.99\" size=\"small\" type=\"success\" :bordered=\"false\" round>\n                        当前命中\n                      </n-tag>\n                      <n-tag v-else size=\"small\" type=\"info\" :bordered=\"false\" round>\n                        上下文扩展\n                      </n-tag>\n                    </n-space>\n                  </template>\n                  <template #description>\n                    <n-text depth=\"3\" style=\"white-space: pre-wrap; line-height: 1.6; font-size: 13px\">{{ truncateContent(chunk.content || '', 300) }}</n-text>\n                    <div v-if=\"chunk.filePath\" style=\"margin-top: 6px\">\n                      <n-button text size=\"small\" type=\"primary\" @click=\"handleJumpToReader(chunk)\">\n                        <template #icon><n-icon :component=\"BookOutline\" /></template>\n                        原位阅读 (第 {{ chunk.startLine || 1 }} 行)\n                      </n-button>\n                    </div>\n                  </template>\n                </n-thing>\n              </n-list-item>\n            </n-list>\n          </n-card>\n        </n-space>\n      </n-spin>\n    </n-modal>\n  </n-space>\n";
component.template = enableLexicalSearchTemplate(component.template);
export default component;
