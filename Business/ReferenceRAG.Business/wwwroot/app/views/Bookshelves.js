import { defineComponent as _defineComponent, ref, computed, onMounted, watch } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import { useMessage, useDialog } from 'naive-ui';
import {
    BookOutline, AddOutline, TrashOutline, SettingsOutline, OpenOutline,
    RefreshOutline, SearchOutline, GitNetworkOutline, CheckmarkCircleOutline,
    LayersOutline, PlayOutline, KeyOutline, DocumentTextOutline
} from '@vicons/ionicons5';
import { bookshelvesApi, knowledgeBasesApi, knowledgeBaseSearchApi, graphApi } from '/app/api/index.js';
import { useBreakpoints } from '/core/responsive.js';
import { formatChunkingSpecOptionLabel } from '/shared/chunking-spec.js';

const Bookshelves = /*@__PURE__*/ _defineComponent({
    name: 'Bookshelves',
    setup() {
        const router = useRouter();
        const route = useRoute();
        const message = useMessage();
        const dialog = useDialog();
        const { isMobile } = useBreakpoints();

        const loadingShelves = ref(false);
        const loadingBooks = ref(false);
        const shelves = ref([]);
        const selectedShelfId = ref('');
        const books = ref([]);
        const totalBooks = ref(0);
        const bookSearch = ref('');
        const bookPage = ref(1);
        const bookPageSize = ref(50);

        const chunkingSpecs = ref([]);
        const embeddingSpecs = ref([]);
        const shelfTemplates = ref([]);
        const uploadMeta = ref({ enabled: true, maxUploadBytes: 200 * 1024 * 1024, maxUploadMiB: 200, allowedExtensions: [] });
        const featureEnabled = computed(() => uploadMeta.value?.enabled !== false);

        // 上传状态与批量队列
        const fileInputRef = ref(null);
        const uploading = ref(false);
        const uploadProgress = ref(0);
        const uploadQueue = ref([]); // [{ id, name, size, status: 'pending'|'uploading'|'done'|'conflict'|'error', detail }]
        const autoProcessMode = ref('none');
        const showConflictModal = ref(false);
        const conflictInfo = ref(null); // { file, fileName, suggestedFileName, existingBookId, queueItemId }
        let conflictResolver = null;

        // 新建/编辑书架模态框
        const showShelfModal = ref(false);
        const shelfModalMode = ref('create');
        const savingShelf = ref(false);
        const shelfForm = ref({
            id: '',
            name: '',
            description: '',
            templateId: '',
            embeddingSpecId: 'spec_lexical_only',
            chunkingSpecId: 'spec_chunk_lexical_paragraph'
        });

        // 单书快速工作台抽屉
        const showBookDrawer = ref(false);
        const activeBook = ref(null);
        const activeTab = ref('config');
        const busyAction = ref(''); // 'config' | 'chunk' | 'embed' | 'graph' | 'full' | 'verify' | 'search'

        const bookConfigForm = ref({
            chunkingSpecId: null,
            inlineMaxTokens: null,
            inlineMinTokens: null,
            inlineOverlapTokens: null,
            inlineStrategyType: null,
            enableOcr: false,
            startPage: null,
            maxPages: null,
            graphStrategy: 'auto',
            graphTier: 'auto'
        });

        const verifyData = ref(null);
        const bookSearchQuery = ref('');
        const bookSearchMode = ref('auto');
        const bookSearchResults = ref(null);
        const compareResults = ref(null);
        const bookGraphData = ref(null);

        const selectedShelf = computed(() => shelves.value.find(s => s.id === selectedShelfId.value) || null);

        const embeddingOptions = computed(() => {
            const opts = embeddingSpecs.value.map(s => ({
                label: s.id === 'spec_lexical_only'
                    ? '⚡ 纯词法模式 (FTS5 BM25 / 免模型 / 0显存)'
                    : `${s.modelName} (${s.dimension}维 / ${s.id})`,
                value: s.id
            }));
            if (!opts.some(o => o.value === 'spec_lexical_only')) {
                opts.unshift({ label: '⚡ 纯词法模式 (FTS5 BM25 / 免模型 / 0显存)', value: 'spec_lexical_only' });
            }
            return opts;
        });

        const chunkingOptions = computed(() =>
            chunkingSpecs.value.map(s => ({
                label: formatChunkingSpecOptionLabel(s),
                value: s.id
            }))
        );

        const autoProcessOptions = [
            { label: '仅上传落盘（稍后手动调参）', value: 'none' },
            { label: '上传后立即切片', value: 'chunk' },
            { label: '上传后切片 + 向量化', value: 'chunk_embed' },
            { label: '上传后全流程（切片+向量+图谱）', value: 'full' }
        ];

        const graphStrategyOptions = [
            { label: '自动 (auto)', value: 'auto' },
            { label: '两阶段快速 (two_phase_fast)', value: 'two_phase_fast' },
            { label: '高频实体优先 (top_frequency)', value: 'top_frequency' }
        ];

        const graphTierOptions = [
            { label: '自动 (auto)', value: 'auto' },
            { label: '精简 (compact)', value: 'compact' },
            { label: '标准 (standard)', value: 'standard' },
            { label: '详尽 (rich)', value: 'rich' }
        ];

        const formatBytes = (bytes) => {
            if (!bytes || bytes <= 0) return '0 B';
            if (bytes < 1024) return `${bytes} B`;
            if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
            return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
        };

        const parseStatusTagType = (status) => {
            if (status === 'Success') return 'success';
            if (status === 'Uploaded') return 'info';
            if (status === 'ScannedPdfNeedsOcr' || status === 'QualityRejected') return 'warning';
            if (status === 'ExtractionFailed') return 'error';
            return 'default';
        };

        const embeddingTagType = (status) => {
            if (status === 'Ready') return 'success';
            if (status === 'Pending') return 'warning';
            if (status === 'Degraded' || status === 'Failed') return 'error';
            return 'default';
        };

        const graphTagType = (status) => {
            if (status === 'Ready') return 'success';
            if (status === 'Running') return 'info';
            if (status === 'Failed') return 'error';
            return 'default';
        };

        const loadSpecsAndMeta = async () => {
            try {
                const [metaRes, tplRes, embRes, chunkRes] = await Promise.allSettled([
                    bookshelvesApi.getMeta(),
                    bookshelvesApi.getTemplates(),
                    knowledgeBasesApi.getEmbeddingSpecs(),
                    knowledgeBasesApi.getChunkingSpecs(false)
                ]);
                if (metaRes.status === 'fulfilled' && metaRes.value?.data) uploadMeta.value = metaRes.value.data;
                if (tplRes.status === 'fulfilled' && Array.isArray(tplRes.value?.data)) shelfTemplates.value = tplRes.value.data;
                if (embRes.status === 'fulfilled' && Array.isArray(embRes.value?.data)) embeddingSpecs.value = embRes.value.data;
                if (chunkRes.status === 'fulfilled' && Array.isArray(chunkRes.value?.data)) chunkingSpecs.value = chunkRes.value.data;
            } catch { /* ignore */ }
        };

        const loadShelves = async () => {
            loadingShelves.value = true;
            try {
                const res = await bookshelvesApi.getAll();
                shelves.value = Array.isArray(res.data) ? res.data : [];
                const queryShelfId = route.query?.shelfId ? String(route.query.shelfId) : '';
                if (queryShelfId && shelves.value.some(s => s.id === queryShelfId)) {
                    selectedShelfId.value = queryShelfId;
                } else if (!selectedShelfId.value || !shelves.value.some(s => s.id === selectedShelfId.value)) {
                    selectedShelfId.value = shelves.value[0]?.id || '';
                }
            } catch (err) {
                message.error('加载书架列表失败: ' + (err.response?.data?.message || err.message));
            } finally {
                loadingShelves.value = false;
            }
        };

        const loadBooks = async () => {
            if (!selectedShelfId.value) {
                books.value = [];
                totalBooks.value = 0;
                return;
            }
            loadingBooks.value = true;
            try {
                const res = await bookshelvesApi.listBooks(selectedShelfId.value, {
                    page: bookPage.value,
                    pageSize: bookPageSize.value,
                    search: bookSearch.value.trim() || undefined
                });
                books.value = res.data?.items || [];
                totalBooks.value = res.data?.totalCount || 0;
                if (activeBook.value) {
                    const refreshed = books.value.find(b => b.id === activeBook.value.id);
                    if (refreshed) activeBook.value = refreshed;
                }
            } catch (err) {
                message.error('加载书籍列表失败: ' + (err.response?.data?.message || err.message));
            } finally {
                loadingBooks.value = false;
            }
        };

        watch(selectedShelfId, () => {
            bookPage.value = 1;
            showBookDrawer.value = false;
            activeBook.value = null;
            loadBooks();
        });

        const selectShelf = (shelfId) => {
            selectedShelfId.value = shelfId;
        };

        const applyShelfTemplate = (tpl) => {
            if (!tpl) return;
            shelfForm.value.templateId = tpl.id;
            shelfForm.value.chunkingSpecId = tpl.chunkingSpecId || 'spec_chunk_default';
            if (tpl.embeddingSpecId) {
                shelfForm.value.embeddingSpecId = tpl.embeddingSpecId;
            } else {
                const firstVec = embeddingOptions.value.find(o => o.value !== 'spec_lexical_only');
                shelfForm.value.embeddingSpecId = firstVec ? firstVec.value : 'spec_lexical_only';
            }
        };

        const openCreateShelfModal = () => {
            shelfModalMode.value = 'create';
            shelfForm.value = {
                id: '',
                name: '',
                description: '',
                templateId: '',
                embeddingSpecId: 'spec_lexical_only',
                chunkingSpecId: 'spec_chunk_lexical_paragraph'
            };
            showShelfModal.value = true;
        };

        const openEditShelfModal = (shelf) => {
            shelfModalMode.value = 'edit';
            shelfForm.value = {
                id: shelf.id,
                name: shelf.name,
                description: shelf.description || '',
                templateId: '',
                embeddingSpecId: shelf.embeddingSpecId,
                chunkingSpecId: shelf.chunkingSpecId
            };
            showShelfModal.value = true;
        };

        const saveShelf = async () => {
            if (!shelfForm.value.name.trim()) {
                message.warning('请输入书架名称');
                return;
            }
            savingShelf.value = true;
            try {
                if (shelfModalMode.value === 'create') {
                    const res = await bookshelvesApi.create({
                        name: shelfForm.value.name.trim(),
                        description: shelfForm.value.description.trim() || null,
                        templateId: shelfForm.value.templateId || null,
                        embeddingSpecId: shelfForm.value.embeddingSpecId,
                        chunkingSpecId: shelfForm.value.chunkingSpecId
                    });
                    message.success('书架创建成功');
                    showShelfModal.value = false;
                    await loadShelves();
                    if (res.data?.id) selectedShelfId.value = res.data.id;
                } else {
                    await bookshelvesApi.update(shelfForm.value.id, {
                        name: shelfForm.value.name.trim(),
                        description: shelfForm.value.description.trim() || null,
                        embeddingSpecId: shelfForm.value.embeddingSpecId,
                        chunkingSpecId: shelfForm.value.chunkingSpecId
                    });
                    message.success('书架配置已更新');
                    showShelfModal.value = false;
                    await loadShelves();
                }
            } catch (err) {
                message.error('保存书架失败: ' + (err.response?.data?.message || err.message));
            } finally {
                savingShelf.value = false;
            }
        };

        const confirmDeleteShelf = (shelf) => {
            dialog.warning({
                title: `删除书架「${shelf.name}」？`,
                content: `将永久删除该书架内的全部文件（${shelf.bookCount} 本）、切片、向量与图谱数据，且不可恢复。`,
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await bookshelvesApi.delete(shelf.id);
                        message.success('书架已删除');
                        if (selectedShelfId.value === shelf.id) selectedShelfId.value = '';
                        await loadShelves();
                    } catch (err) {
                        message.error('删除书架失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        const triggerFileSelect = () => {
            if (!selectedShelfId.value) {
                message.warning('请先创建或选择一个书架');
                return;
            }
            if (fileInputRef.value) {
                fileInputRef.value.value = '';
                fileInputRef.value.click();
            }
        };

        const performUpload = async (file, conflictPolicy = 'prompt', queueItemId = null) => {
            if (!selectedShelfId.value || !file) return { status: 'error' };
            const qItem = queueItemId ? uploadQueue.value.find(q => q.id === queueItemId) : null;
            if (file.size > uploadMeta.value.maxUploadBytes) {
                const msg = `超过上限（${uploadMeta.value.maxUploadMiB} MiB）`;
                if (qItem) { qItem.status = 'error'; qItem.detail = msg; }
                message.error(`${file.name}: ${msg}`);
                return { status: 'error' };
            }
            uploading.value = true;
            uploadProgress.value = 0;
            if (qItem) { qItem.status = 'uploading'; qItem.detail = '0%'; }
            try {
                const res = await bookshelvesApi.uploadBook(selectedShelfId.value, file, {
                    conflictPolicy,
                    autoProcess: autoProcessMode.value,
                    onUploadProgress: (evt) => {
                        if (evt.total > 0) {
                            const pct = Math.round((evt.loaded * 100) / evt.total);
                            uploadProgress.value = pct;
                            if (qItem) qItem.detail = `${pct}%`;
                        }
                    }
                });
                const action = res.data?.actionTaken;
                const actionText = action === 'renamed' ? '已自动重命名' : action === 'replaced' ? '已覆盖替换' : '上传成功';
                if (qItem) { qItem.status = 'done'; qItem.detail = actionText; }
                message.success(`${actionText}: ${res.data?.book?.fileName || file.name}`);
                await Promise.all([loadBooks(), loadShelves()]);
                return { status: 'done' };
            } catch (err) {
                if (err.response?.status === 409 && err.response?.data?.code === 'FileAlreadyExists') {
                    if (qItem) { qItem.status = 'conflict'; qItem.detail = '同名冲突，等待选择'; }
                    return {
                        status: 'conflict',
                        info: {
                            file,
                            queueItemId,
                            fileName: err.response.data.fileName,
                            suggestedFileName: err.response.data.suggestedFileName,
                            existingBookId: err.response.data.existingBookId
                        }
                    };
                }
                const msg = err.response?.data?.message || err.message;
                if (qItem) { qItem.status = 'error'; qItem.detail = msg; }
                message.error('上传失败: ' + msg);
                return { status: 'error' };
            } finally {
                uploading.value = false;
                uploadProgress.value = 0;
            }
        };

        const waitForConflictDecision = (info) => new Promise((resolve) => {
            conflictInfo.value = info;
            conflictResolver = resolve;
            showConflictModal.value = true;
        });

        const clearUploadQueue = () => { uploadQueue.value = []; };

        const queueTagType = (status) => {
            if (status === 'done') return 'success';
            if (status === 'uploading') return 'info';
            if (status === 'conflict') return 'warning';
            if (status === 'skipped') return 'default';
            if (status === 'error') return 'error';
            return 'default';
        };

        const onFileInputChange = async (e) => {
            const files = Array.from(e.target?.files || []);
            if (!files.length) return;
            const items = files.map((file, idx) => ({
                id: `${Date.now()}_${idx}`,
                name: file.name,
                size: file.size,
                status: 'pending',
                detail: '排队中'
            }));
            uploadQueue.value = items;
            for (let i = 0; i < files.length; i++) {
                const outcome = await performUpload(files[i], 'prompt', items[i].id);
                if (outcome.status === 'conflict') {
                    const policy = await waitForConflictDecision(outcome.info);
                    if (policy) {
                        await performUpload(files[i], policy, items[i].id);
                    } else {
                        const qItem = uploadQueue.value.find(q => q.id === items[i].id);
                        if (qItem) { qItem.status = 'skipped'; qItem.detail = '已跳过'; }
                    }
                }
            }
        };

        const resolveConflict = (policy) => {
            showConflictModal.value = false;
            conflictInfo.value = null;
            const fn = conflictResolver;
            conflictResolver = null;
            if (fn) fn(policy);
        };

        const confirmDeleteBook = (book) => {
            dialog.warning({
                title: `删除书籍「${book.fileName}」？`,
                content: '将同步删除该书的物理文件、全部切片、向量与图谱关联。',
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await bookshelvesApi.deleteBook(selectedShelfId.value, book.id);
                        message.success('书籍已删除');
                        if (activeBook.value?.id === book.id) {
                            showBookDrawer.value = false;
                            activeBook.value = null;
                        }
                        await Promise.all([loadBooks(), loadShelves()]);
                    } catch (err) {
                        message.error('删除失败: ' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        const syncBookConfigForm = (book) => {
            const ov = book?.overrideConfig || {};
            bookConfigForm.value = {
                chunkingSpecId: ov.chunkingSpecId || null,
                inlineMaxTokens: ov.inlineMaxTokens ?? null,
                inlineMinTokens: ov.inlineMinTokens ?? null,
                inlineOverlapTokens: ov.inlineOverlapTokens ?? null,
                inlineStrategyType: ov.inlineStrategyType || null,
                enableOcr: Boolean(ov.enableOcr),
                startPage: ov.startPage ?? null,
                maxPages: ov.maxPages ?? null,
                graphStrategy: ov.graphStrategy || 'auto',
                graphTier: ov.graphTier || 'auto'
            };
        };

        const openBookWorkbench = async (book, tab = 'config') => {
            activeBook.value = book;
            activeTab.value = tab;
            verifyData.value = null;
            bookSearchResults.value = null;
            compareResults.value = null;
            bookGraphData.value = null;
            syncBookConfigForm(book);
            showBookDrawer.value = true;
            try {
                const fresh = await bookshelvesApi.getBook(selectedShelfId.value, book.id);
                if (fresh?.data && activeBook.value?.id === book.id) {
                    activeBook.value = fresh.data;
                    syncBookConfigForm(fresh.data);
                }
            } catch { /* keep cached row */ }
            if (tab === 'verify') await runVerifyBook();
            if (tab === 'graph') await loadBookGraph();
        };

        const saveBookConfig = async (reset = false) => {
            if (!activeBook.value) return;
            busyAction.value = 'config';
            try {
                const payload = reset ? { resetToShelfDefault: true } : { ...bookConfigForm.value };
                const res = await bookshelvesApi.updateBookConfig(selectedShelfId.value, activeBook.value.id, payload);
                activeBook.value = res.data;
                syncBookConfigForm(res.data);
                message.success(reset ? '已恢复继承书架默认配置' : '单书配置已保存');
                await loadBooks();
            } catch (err) {
                message.error('保存单书配置失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runChunkBook = async (embedAfterChunk = false) => {
            if (!activeBook.value) return;
            busyAction.value = embedAfterChunk ? 'full' : 'chunk';
            try {
                const res = await bookshelvesApi.chunkBook(selectedShelfId.value, activeBook.value.id, {
                    enableOcr: bookConfigForm.value.enableOcr,
                    startPage: bookConfigForm.value.startPage,
                    maxPages: bookConfigForm.value.maxPages,
                    embedAfterChunk
                });
                const d = res.data;
                message.success(`切片完成：${d.chunkCount} 切片（${d.durationMs}ms，向量状态: ${d.embeddingStatus}）`);
                await Promise.all([loadBooks(), loadShelves()]);
            } catch (err) {
                message.error('快速切片失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runEmbedBook = async () => {
            if (!activeBook.value) return;
            busyAction.value = 'embed';
            try {
                const res = await bookshelvesApi.embedBook(selectedShelfId.value, activeBook.value.id);
                const d = res.data;
                if (d.status === 'Ready') {
                    message.success(`向量化完成：${d.embeddedChunks}/${d.totalChunks} 切片（${d.durationMs}ms）`);
                } else {
                    message.warning(`向量化状态 ${d.status}: ${d.warning || '请检查模型服务'}`);
                }
                await Promise.all([loadBooks(), loadShelves()]);
            } catch (err) {
                message.error('快速向量化失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runBuildBookGraph = async () => {
            if (!activeBook.value) return;
            busyAction.value = 'graph';
            try {
                const res = await bookshelvesApi.buildBookGraph(selectedShelfId.value, activeBook.value.id, {
                    strategy: bookConfigForm.value.graphStrategy,
                    tier: bookConfigForm.value.graphTier
                });
                const d = res.data;
                if (d.status === 'Ready') {
                    message.success(`单书图谱生成完成：${d.nodeCount} 节点 / ${d.edgeCount} 边（${d.durationMs}ms）`);
                } else {
                    message.warning(d.message || '图谱构建未产出节点');
                }
                await Promise.all([loadBooks(), loadShelves(), loadBookGraph()]);
            } catch (err) {
                message.error('图谱生成失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runVerifyBook = async () => {
            if (!activeBook.value) return;
            busyAction.value = 'verify';
            try {
                const res = await bookshelvesApi.verifyBook(selectedShelfId.value, activeBook.value.id);
                verifyData.value = res.data;
                if (res.data?.book) activeBook.value = res.data.book;
            } catch (err) {
                message.error('快速验证失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runBookSearch = async () => {
            if (!activeBook.value || !bookSearchQuery.value.trim()) {
                message.warning('请输入要验证的搜索内容');
                return;
            }
            busyAction.value = 'search';
            try {
                const res = await knowledgeBaseSearchApi.search({
                    query: bookSearchQuery.value.trim(),
                    mode: bookSearchMode.value,
                    knowledgeBaseIds: [selectedShelfId.value],
                    documentIds: [activeBook.value.id],
                    topK: 10
                });
                bookSearchResults.value = res.data;
            } catch (err) {
                message.error('书内搜索失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const runCompareBook = async () => {
            if (!activeBook.value || !bookSearchQuery.value.trim()) {
                message.warning('请输入要对比的搜索内容');
                return;
            }
            busyAction.value = 'compare';
            try {
                const res = await bookshelvesApi.compareBook(selectedShelfId.value, activeBook.value.id, {
                    query: bookSearchQuery.value.trim(),
                    mode: bookSearchMode.value,
                    topK: 5
                });
                compareResults.value = res.data;
            } catch (err) {
                message.error('对比基准失败: ' + (err.response?.data?.message || err.message));
            } finally {
                busyAction.value = '';
            }
        };

        const loadBookGraph = async () => {
            if (!activeBook.value) return;
            try {
                const res = await graphApi.view({
                    kbId: selectedShelfId.value,
                    documentId: activeBook.value.sourceKey,
                    maxNodes: 80
                });
                bookGraphData.value = res.data;
            } catch {
                bookGraphData.value = null;
            }
        };

        const openFullGraph = () => {
            if (!activeBook.value) return;
            router.push({ path: '/graph', query: { kbId: selectedShelfId.value, documentId: activeBook.value.sourceKey } });
        };

        watch(activeTab, (tab) => {
            if (!showBookDrawer.value || !activeBook.value) return;
            if (tab === 'verify' && !verifyData.value) runVerifyBook();
            if (tab === 'graph' && !bookGraphData.value) loadBookGraph();
        });

        onMounted(async () => {
            await loadSpecsAndMeta();
            await loadShelves();
        });

        return {
            isMobile, loadingShelves, loadingBooks, shelves, selectedShelfId, selectedShelf,
            books, totalBooks, bookSearch, uploadMeta, featureEnabled, shelfTemplates, fileInputRef, uploading, uploadProgress, uploadQueue,
            autoProcessMode, autoProcessOptions, showConflictModal, conflictInfo,
            showShelfModal, shelfModalMode, savingShelf, shelfForm,
            embeddingOptions, chunkingOptions, graphStrategyOptions, graphTierOptions,
            showBookDrawer, activeBook, activeTab, busyAction, bookConfigForm,
            verifyData, bookSearchQuery, bookSearchMode, bookSearchResults, compareResults, bookGraphData,
            formatBytes, parseStatusTagType, embeddingTagType, graphTagType, queueTagType,
            loadShelves, loadBooks, selectShelf, openCreateShelfModal, openEditShelfModal, applyShelfTemplate,
            saveShelf, confirmDeleteShelf, triggerFileSelect, onFileInputChange, resolveConflict, clearUploadQueue,
            confirmDeleteBook, openBookWorkbench, saveBookConfig, runChunkBook, runEmbedBook,
            runBuildBookGraph, runVerifyBook, runBookSearch, runCompareBook, loadBookGraph, openFullGraph,
            BookOutline, AddOutline, TrashOutline, SettingsOutline, OpenOutline,
            RefreshOutline, SearchOutline, GitNetworkOutline, CheckmarkCircleOutline,
            LayersOutline, PlayOutline, KeyOutline, DocumentTextOutline
        };
    },
    template: `
  <div style="padding: 16px;">
    <n-card style="margin-bottom: 16px;">
      <n-page-header title="快速书架" subtitle="基于内部锁定知识库模式：只允许增删文件，按书籍为单位快速调参、切片、向量化、建图与验证搜索">
        <template #extra>
          <n-space>
            <n-tag type="warning" :bordered="false" round>
              <template #icon><n-icon :component="KeyOutline" /></template>
              单文件上限 {{ uploadMeta.maxUploadMiB }} MiB
            </n-tag>
            <n-button secondary @click="loadShelves">
              <template #icon><n-icon :component="RefreshOutline" /></template>
              刷新
            </n-button>
            <n-button type="primary" :disabled="!featureEnabled" @click="openCreateShelfModal">
              <template #icon><n-icon :component="AddOutline" /></template>
              新建书架
            </n-button>
          </n-space>
        </template>
      </n-page-header>
      <n-alert v-if="!featureEnabled" type="error" style="margin-top: 12px;">
        快速书架功能已通过 <n-text code>Bookshelf:Enabled=false</n-text> 降级为只读模式，创建、上传与处理操作已暂停。
      </n-alert>
    </n-card>

    <n-grid cols="1 m:4" responsive="screen" :x-gap="16" :y-gap="16">
      <!-- 左侧：书架列表 -->
      <n-gi span="1">
        <n-card title="书架列表" size="small">
          <n-spin :show="loadingShelves">
            <n-list v-if="shelves.length > 0" clickable hoverable>
              <n-list-item
                v-for="shelf in shelves"
                :key="shelf.id"
                :style="shelf.id === selectedShelfId ? 'background: rgba(24,160,88,0.12); border-radius: 6px;' : ''"
                @click="selectShelf(shelf.id)"
              >
                <n-thing :title="shelf.name">
                  <template #header-extra>
                    <n-space :size="4" @click.stop>
                      <n-button size="tiny" quaternary :disabled="!featureEnabled" @click="openEditShelfModal(shelf)">
                        <template #icon><n-icon :component="SettingsOutline" /></template>
                      </n-button>
                      <n-button size="tiny" quaternary type="error" :disabled="!featureEnabled" @click="confirmDeleteShelf(shelf)">
                        <template #icon><n-icon :component="TrashOutline" /></template>
                      </n-button>
                    </n-space>
                  </template>
                  <template #description>
                    <n-space :size="4" wrap style="margin-top: 4px;">
                      <n-tag size="tiny" :type="shelf.mode === 'PureLexical' ? 'info' : 'success'" :bordered="false">
                        {{ shelf.mode === 'PureLexical' ? '纯词法' : '混合向量' }}
                      </n-tag>
                      <n-tag size="tiny" type="default" :bordered="false">{{ shelf.bookCount }} 本</n-tag>
                      <n-tag size="tiny" type="default" :bordered="false">{{ shelf.chunkCount }} 切片</n-tag>
                    </n-space>
                  </template>
                </n-thing>
              </n-list-item>
            </n-list>
            <n-empty v-else description="暂无书架，点击右上角创建" />
          </n-spin>
        </n-card>
      </n-gi>

      <!-- 右侧：选中书架的书籍管理 -->
      <n-gi span="3">
        <n-card v-if="selectedShelf" size="small">
          <template #header>
            <n-space align="center" :size="8">
              <n-icon :component="BookOutline" />
              <span>{{ selectedShelf.name }}</span>
              <n-tag size="small" type="warning" :bordered="false" round>🔒 内部源已锁定·仅允许增删</n-tag>
            </n-space>
          </template>
          <template #header-extra>
            <n-space :size="8">
              <n-select v-model:value="autoProcessMode" :options="autoProcessOptions" size="small" style="width: 210px;" />
              <n-button type="primary" size="small" :disabled="!featureEnabled" :loading="uploading" @click="triggerFileSelect">
                <template #icon><n-icon :component="OpenOutline" /></template>
                上传书籍
              </n-button>
              <input ref="fileInputRef" type="file" multiple style="display: none;" @change="onFileInputChange" />
            </n-space>
          </template>

          <n-space vertical :size="12">
            <n-alert type="info" :show-icon="true">
              托管路径：<n-text code>{{ selectedShelf.lockedRootPath }}</n-text> ｜ 默认切片：<n-text code>{{ selectedShelf.chunkingSpecId }}</n-text> ｜ 模型：<n-text code>{{ selectedShelf.embeddingSpecId }}</n-text>
            </n-alert>

            <n-progress v-if="uploading" type="line" :percentage="uploadProgress" status="info" :indicator-placement="'inside'" />

            <n-card v-if="uploadQueue.length > 0" size="small" title="批量上传队列">
              <template #header-extra>
                <n-button size="tiny" quaternary :disabled="uploading" @click="clearUploadQueue">清空</n-button>
              </template>
              <n-list size="small" bordered>
                <n-list-item v-for="q in uploadQueue" :key="q.id">
                  <n-space justify="space-between" align="center" style="width: 100%;">
                    <n-text style="font-size: 12px;">{{ q.name }} ({{ formatBytes(q.size) }})</n-text>
                    <n-tag size="tiny" :type="queueTagType(q.status)">{{ q.detail }}</n-tag>
                  </n-space>
                </n-list-item>
              </n-list>
            </n-card>

            <n-space justify="space-between" align="center">
              <n-input v-model:value="bookSearch" placeholder="按书名/文件名筛选" clearable style="max-width: 300px;" @keyup.enter="loadBooks" @clear="loadBooks">
                <template #prefix><n-icon :component="SearchOutline" /></template>
              </n-input>
              <n-space :size="8" align="center">
                <n-text depth="3">共 {{ totalBooks }} 本书</n-text>
                <n-button size="small" secondary @click="loadBooks">刷新书籍</n-button>
              </n-space>
            </n-space>

            <n-spin :show="loadingBooks">
              <n-list v-if="books.length > 0" bordered>
                <n-list-item v-for="book in books" :key="book.id">
                  <n-thing :title="book.fileName">
                    <template #header-extra>
                      <n-space :size="6">
                        <n-button size="small" type="primary" secondary @click="openBookWorkbench(book, 'config')">
                          <template #icon><n-icon :component="PlayOutline" /></template>
                          快速工作台
                        </n-button>
                        <n-button size="small" secondary @click="openBookWorkbench(book, 'search')">
                          <template #icon><n-icon :component="SearchOutline" /></template>
                          书内搜
                        </n-button>
                        <n-button size="small" quaternary type="error" :disabled="!featureEnabled" @click="confirmDeleteBook(book)">
                          <template #icon><n-icon :component="TrashOutline" /></template>
                        </n-button>
                      </n-space>
                    </template>
                    <template #description>
                      <n-space :size="6" wrap align="center" style="margin-top: 6px;">
                        <n-tag size="small" :type="parseStatusTagType(book.parseStatus)" :bordered="false">
                          解析: {{ book.parseStatus }}
                        </n-tag>
                        <n-tag size="small" type="default" :bordered="false">
                          切片: {{ book.chunkCount }}
                        </n-tag>
                        <n-tag size="small" :type="embeddingTagType(book.embeddingStatus)" :bordered="false">
                          向量: {{ book.embeddingStatus }} ({{ book.vectorCount }}/{{ book.chunkCount }})
                        </n-tag>
                        <n-tag size="small" :type="graphTagType(book.graphStatus)" :bordered="false">
                          图谱: {{ book.graphStatus }} ({{ book.graphNodeCount }})
                        </n-tag>
                        <n-tag v-if="book.hasConfigOverride" size="small" type="warning" round>单书已覆写</n-tag>
                        <n-text depth="3" style="font-size: 12px;">{{ formatBytes(book.fileSizeBytes) }}</n-text>
                      </n-space>
                    </template>
                  </n-thing>
                </n-list-item>
              </n-list>
              <n-empty v-else description="书架暂无书籍，点击右上角上传 PDF / EPUB / DOCX / TXT / MD" />
            </n-spin>
          </n-space>
        </n-card>
        <n-card v-else>
          <n-empty description="请选择或创建一个书架" />
        </n-card>
      </n-gi>
    </n-grid>

    <!-- 新建/编辑书架模态框 -->
    <n-modal v-model:show="showShelfModal" preset="card" :title="shelfModalMode === 'create' ? '新建快速书架' : '编辑书架配置'" style="width: 520px; max-width: 95vw;">
      <n-form label-placement="top">
        <n-form-item v-if="shelfModalMode === 'create' && shelfTemplates.length > 0" label="快速模板（可选）">
          <n-space wrap :size="6">
            <n-button
              v-for="tpl in shelfTemplates"
              :key="tpl.id"
              size="small"
              :type="shelfForm.templateId === tpl.id ? 'primary' : 'default'"
              secondary
              @click="applyShelfTemplate(tpl)"
            >
              {{ tpl.name }}
            </n-button>
          </n-space>
        </n-form-item>
        <n-form-item label="书架名称" required>
          <n-input v-model:value="shelfForm.name" placeholder="例如：计算机科学精读架" />
        </n-form-item>
        <n-form-item label="描述">
          <n-input v-model:value="shelfForm.description" type="textarea" :rows="2" placeholder="可选描述" />
        </n-form-item>
        <n-form-item label="向量模型规格（Embedding）">
          <n-select v-model:value="shelfForm.embeddingSpecId" :options="embeddingOptions" filterable />
        </n-form-item>
        <n-form-item label="默认切片规格（ChunkingSpec）">
          <n-select v-model:value="shelfForm.chunkingSpecId" :options="chunkingOptions" filterable />
        </n-form-item>
      </n-form>
      <template #footer>
        <n-space justify="end">
          <n-button @click="showShelfModal = false">取消</n-button>
          <n-button type="primary" :loading="savingShelf" @click="saveShelf">保存</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 同名文件冲突选择弹窗 -->
    <n-modal v-model:show="showConflictModal" preset="card" title="检测到同名文件" style="width: 480px; max-width: 95vw;" :mask-closable="false">
      <n-space vertical :size="12">
        <n-alert type="warning">
          书架中已存在文件 <n-text code>{{ conflictInfo?.fileName }}</n-text>。请选择处理方式：
        </n-alert>
        <n-text depth="3">若选择「重命名共存」，新文件将保存为 <n-text code>{{ conflictInfo?.suggestedFileName }}</n-text>。</n-text>
      </n-space>
      <template #footer>
        <n-space justify="end">
          <n-button @click="resolveConflict(null)">跳过此文件</n-button>
          <n-button type="info" @click="resolveConflict('rename')">重命名共存</n-button>
          <n-button type="warning" @click="resolveConflict('replace')">覆盖替换</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 单书快速工作台抽屉 -->
    <n-drawer v-model:show="showBookDrawer" :placement="isMobile ? 'bottom' : 'right'" :width="isMobile ? '100%' : 680" :height="isMobile ? '88dvh' : '100%'">
      <n-drawer-content :title="'单书工作台 - ' + (activeBook?.fileName || '')">
        <n-tabs v-if="activeBook" v-model:value="activeTab" type="line">
          <n-tab-pane name="config" tab="配置与处理">
            <n-space vertical :size="14">
              <n-alert type="info">
                向量模型由书架统一锁定为 <n-text code>{{ selectedShelf?.embeddingSpecId }}</n-text>（单书禁止换模型以保证同库向量空间可比）。
              </n-alert>
              <n-space wrap :size="8">
                <n-button type="primary" :disabled="!featureEnabled" :loading="busyAction === 'chunk'" @click="runChunkBook(false)">
                  <template #icon><n-icon :component="LayersOutline" /></template>
                  快速切片
                </n-button>
                <n-button type="success" :disabled="!featureEnabled || selectedShelf?.mode === 'PureLexical'" :loading="busyAction === 'embed'" @click="runEmbedBook">
                  <template #icon><n-icon :component="PlayOutline" /></template>
                  快速向量化
                </n-button>
                <n-button type="warning" :disabled="!featureEnabled" :loading="busyAction === 'graph'" @click="runBuildBookGraph">
                  <template #icon><n-icon :component="GitNetworkOutline" /></template>
                  快速生成图谱
                </n-button>
                <n-button secondary :disabled="!featureEnabled" :loading="busyAction === 'full'" @click="runChunkBook(true)">
                  切片+向量化
                </n-button>
              </n-space>

              <n-divider style="margin: 4px 0;" />

              <n-form label-placement="left" label-width="120" size="small">
                <n-form-item label="单书切片规格">
                  <n-select v-model:value="bookConfigForm.chunkingSpecId" :options="chunkingOptions" clearable placeholder="默认继承书架" />
                </n-form-item>
                <n-form-item label="内联 MaxTokens">
                  <n-input-number v-model:value="bookConfigForm.inlineMaxTokens" :min="64" :max="8192" clearable placeholder="继承规格" style="width: 100%;" />
                </n-form-item>
                <n-form-item label="内联 Overlap">
                  <n-input-number v-model:value="bookConfigForm.inlineOverlapTokens" :min="0" :max="2048" clearable placeholder="继承规格" style="width: 100%;" />
                </n-form-item>
                <n-form-item label="开启 OCR">
                  <n-switch v-model:value="bookConfigForm.enableOcr" />
                </n-form-item>
                <n-form-item label="起始页 / 页数">
                  <n-space style="width: 100%;">
                    <n-input-number v-model:value="bookConfigForm.startPage" :min="1" clearable placeholder="起始页" />
                    <n-input-number v-model:value="bookConfigForm.maxPages" :min="1" clearable placeholder="最大页数" />
                  </n-space>
                </n-form-item>
                <n-form-item label="图谱抽取策略">
                  <n-select v-model:value="bookConfigForm.graphStrategy" :options="graphStrategyOptions" />
                </n-form-item>
                <n-form-item label="图谱配额档位">
                  <n-select v-model:value="bookConfigForm.graphTier" :options="graphTierOptions" />
                </n-form-item>
              </n-form>

              <n-space justify="end">
                <n-button :disabled="!featureEnabled" @click="saveBookConfig(true)">恢复书架默认</n-button>
                <n-button type="primary" :disabled="!featureEnabled" :loading="busyAction === 'config'" @click="saveBookConfig(false)">保存单书配置</n-button>
              </n-space>
            </n-space>
          </n-tab-pane>

          <n-tab-pane name="verify" tab="快速验证">
            <n-space vertical :size="12">
              <n-button size="small" secondary :loading="busyAction === 'verify'" @click="runVerifyBook">
                <template #icon><n-icon :component="CheckmarkCircleOutline" /></template>
                重新检查
              </n-button>
              <template v-if="verifyData">
                <n-descriptions :column="2" size="small" bordered>
                  <n-descriptions-item label="可检索就绪">
                    <n-tag :type="verifyData.isSearchReady ? 'success' : 'warning'" size="small">{{ verifyData.isSearchReady ? '就绪' : '待处理' }}</n-tag>
                  </n-descriptions-item>
                  <n-descriptions-item label="切片总数">{{ verifyData.totalChunks }}</n-descriptions-item>
                  <n-descriptions-item label="向量覆盖">{{ verifyData.vectorizedChunks }} / {{ verifyData.totalChunks }} ({{ (verifyData.vectorCoverageRatio * 100).toFixed(1) }}%)</n-descriptions-item>
                  <n-descriptions-item label="图谱节点">{{ verifyData.graphNodeCount }}</n-descriptions-item>
                  <n-descriptions-item label="采样总 Token">{{ verifyData.totalTokens }}</n-descriptions-item>
                  <n-descriptions-item label="平均 Token">{{ verifyData.avgTokensPerChunk }}</n-descriptions-item>
                </n-descriptions>
                <n-alert v-for="(w, idx) in verifyData.warnings" :key="idx" type="warning" size="small">{{ w }}</n-alert>
                <n-list v-if="verifyData.sampleChunks?.length" bordered size="small">
                  <n-list-item v-for="sc in verifyData.sampleChunks" :key="sc.id">
                    <n-space vertical :size="4">
                      <n-space :size="6">
                        <n-tag size="tiny">#{{ sc.ordinal }}</n-tag>
                        <n-tag size="tiny" type="info">{{ sc.tokenCount }} tokens</n-tag>
                        <n-tag size="tiny" :type="sc.hasVector ? 'success' : 'default'">{{ sc.hasVector ? '有向量' : '无向量' }}</n-tag>
                        <n-text v-if="sc.headingPath" depth="3" style="font-size: 12px;">{{ sc.headingPath }}</n-text>
                      </n-space>
                      <n-text style="font-size: 12px; white-space: pre-wrap;">{{ sc.preview }}</n-text>
                    </n-space>
                  </n-list-item>
                </n-list>
              </template>
            </n-space>
          </n-tab-pane>

          <n-tab-pane name="search" tab="书内搜索">
            <n-space vertical :size="12">
              <n-input-group>
                <n-input v-model:value="bookSearchQuery" placeholder="仅在当前单书内搜索..." @keyup.enter="runBookSearch" />
                <n-button type="primary" :loading="busyAction === 'search'" @click="runBookSearch">搜索</n-button>
                <n-button secondary :loading="busyAction === 'compare'" @click="runCompareBook">对比全书架</n-button>
              </n-input-group>
              <n-card v-if="compareResults" size="small" title="单书 vs 全书架检索对比">
                <n-space wrap :size="8">
                  <n-tag size="small" type="info">单书命中: {{ compareResults.bookHitCount }} ({{ compareResults.bookElapsedMs }} ms)</n-tag>
                  <n-tag size="small" type="success">全书架命中: {{ compareResults.shelfHitCount }} ({{ compareResults.shelfElapsedMs }} ms)</n-tag>
                  <n-tag size="small" type="warning">重叠切片: {{ compareResults.overlapChunkCount }}</n-tag>
                  <n-tag size="small" :type="compareResults.targetBookRankInShelf ? 'success' : 'default'">
                    本书最高排名: {{ compareResults.targetBookRankInShelf ? '#' + compareResults.targetBookRankInShelf : '未进 Top-' + compareResults.topK }}
                  </n-tag>
                </n-space>
              </n-card>
              <template v-if="bookSearchResults">
                <n-alert v-if="bookSearchResults.noMatch" type="warning">未在当前书中命中相关证据：{{ bookSearchResults.noMatchReason }}</n-alert>
                <n-list v-else-if="bookSearchResults.hits?.length" bordered size="small">
                  <n-list-item v-for="(hit, idx) in bookSearchResults.hits" :key="idx">
                    <n-space vertical :size="4">
                      <n-space :size="6">
                        <n-tag size="tiny" type="success">分数 {{ Number(hit.score || 0).toFixed(4) }}</n-tag>
                        <n-tag v-for="ch in (hit.channels || [])" :key="ch" size="tiny" type="info">{{ ch }}</n-tag>
                        <n-text depth="3" style="font-size: 12px;">L{{ hit.startLine }}-{{ hit.endLine }}</n-text>
                      </n-space>
                      <n-text style="font-size: 12px; white-space: pre-wrap;">{{ hit.excerpt }}</n-text>
                    </n-space>
                  </n-list-item>
                </n-list>
                <n-empty v-else description="暂无命中结果" />
              </template>
            </n-space>
          </n-tab-pane>

          <n-tab-pane name="graph" tab="单书图谱">
            <n-space vertical :size="12">
              <n-space>
                <n-button size="small" secondary @click="loadBookGraph">刷新预览</n-button>
                <n-button size="small" type="primary" secondary @click="openFullGraph">在知识图谱页面打开</n-button>
              </n-space>
              <template v-if="bookGraphData">
                <n-space :size="8">
                  <n-tag type="info">节点: {{ (bookGraphData.nodes || []).length }}</n-tag>
                  <n-tag type="success">边: {{ (bookGraphData.edges || []).length }}</n-tag>
                </n-space>
                <n-space wrap :size="6">
                  <n-tag v-for="node in (bookGraphData.nodes || []).slice(0, 40)" :key="node.id" size="small" :bordered="false">
                    {{ node.title || node.id }} ({{ node.type }})
                  </n-tag>
                </n-space>
              </template>
              <n-empty v-else description="暂无图谱数据，请先在「配置与处理」中点击「快速生成图谱」" />
            </n-space>
          </n-tab-pane>
        </n-tabs>
      </n-drawer-content>
    </n-drawer>
  </div>
`
});

export default Bookshelves;
