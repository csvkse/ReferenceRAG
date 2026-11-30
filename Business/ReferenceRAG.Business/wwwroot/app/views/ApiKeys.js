import { defineComponent as _defineComponent, ref, reactive, computed, onMounted, h } from 'vue';
import {
    NCard, NSpace, NButton, NTag, NDataTable, NModal, NForm, NFormItem,
    NInput, NCheckbox, NCheckboxGroup, NRadio, NRadioGroup, NRadioButton, NAlert, NText,
    NPopconfirm, NDescriptions, NDescriptionsItem, NDatePicker, useMessage
} from 'naive-ui';
import { apiKeysApi, knowledgeBasesApi, settingsApi } from '/app/api/index.js';
import { loadKbSpecMap, kbModelLabel } from '/shared/kb-label.js';
import { useBreakpoints } from '/core/responsive.js';

const EXPECTED_CATALOG_MODULES = ['chat', 'search', 'files', 'ocr', 'sources', 'index', 'models', 'system'];

const component = /*@__PURE__*/ _defineComponent({
    name: 'ApiKeys',
    setup(__props, { expose: __expose }) {
        __expose();
        const message = useMessage();
        const { isMobile } = useBreakpoints();

        const keys = ref([]);
        const loading = ref(false);
        const metaCatalog = ref({
            categories: [],
            modules: [],
            restActions: [],
            mcpTools: [],
            sources: [],
            knowledgeBases: [],
            catalogDigest: '',
            serverVersion: ''
        });
        const configuredServicePort = ref(7897);

        // 新建/编辑弹窗
        const showModal = ref(false);
        const isEdit = ref(false);
        const currentId = ref(null);
        const submitting = ref(false);

        const form = reactive({
            name: '',
            allowApi: true,
            allowMcp: true,
            allScopes: true,
            selectedScopes: [],
            allTools: true,
            selectedTools: [],
            expiresPreset: 'never',
            expiresAt: null,
            sourceScopeMode: 'all',
            selectedKnowledgeBases: [],
            selectedSources: []
        });

        // 统一权限树搜索与交互状态
        const scopeSearchKeyword = ref('');
        const scopeProtocolFilter = ref('all'); // 'all', 'api', 'mcp'
        const collapsedCategories = ref(new Set());

        // 明文展示弹窗（仅新建一次）
        const showSecretModal = ref(false);
        const createdSecret = reactive({
            name: '',
            rawKey: '',
            keyPrefix: ''
        });

        // 客户端接入指南弹窗
        const showGuideModal = ref(false);
        const guideKey = ref('');

        const catalogDriftWarning = computed(() => {
            const cats = metaCatalog.value.categories || [];
            if (!cats.length) return '';
            const actual = new Set(cats.map(c => c.moduleCode));
            const missing = EXPECTED_CATALOG_MODULES.filter(m => !actual.has(m));
            if (missing.length === 0) return '';
            return `当前连接的服务端目录缺少模块 [${missing.join(', ')}]（当前目录版本: ${metaCatalog.value.catalogDigest || '未知'}），可能正运行旧版后端镜像或未重新编译宿主二进制，请重建并重启后端服务。`;
        });

        const loadCatalog = async () => {
            try {
                const [metaRes, kbRes, specs, settingsRes] = await Promise.all([
                    apiKeysApi.getMetaCatalog(),
                    knowledgeBasesApi.getAll().catch(() => ({ data: [] })),
                    loadKbSpecMap(),
                    settingsApi.get().catch(() => null)
                ]);
                const baseCatalog = metaRes.data || { categories: [], modules: [], mcpTools: [], sources: [] };
                if (!Array.isArray(baseCatalog.knowledgeBases) || baseCatalog.knowledgeBases.length === 0) {
                    baseCatalog.knowledgeBases = kbRes.data || [];
                }
                baseCatalog.kbSpecMap = specs;
                metaCatalog.value = baseCatalog;
                if (settingsRes?.data?.service?.port) {
                    configuredServicePort.value = Number(settingsRes.data.service.port) || 7897;
                }
            } catch (err) {
                console.warn('获取权限元数据失败:', err);
            }
        };
        const kbLabel = (kb) => kbModelLabel(kb, metaCatalog.value.kbSpecMap || {});

        const loadKeys = async () => {
            loading.value = true;
            try {
                const res = await apiKeysApi.getAll();
                keys.value = res.data || [];
            } catch (err) {
                message.error(err.response?.data?.error || err.message || '加载 API Key 列表失败');
            } finally {
                loading.value = false;
            }
        };

        const parseJsonArray = (str) => {
            if (!str) return [];
            try {
                const parsed = JSON.parse(str);
                return Array.isArray(parsed) ? parsed : [];
            } catch {
                return str.split(',').map(s => s.trim()).filter(Boolean);
            }
        };

        // 过滤后的业务分类列表
        const filteredCategories = computed(() => {
            const list = metaCatalog.value.categories || [];
            const kw = scopeSearchKeyword.value.trim().toLowerCase();
            const proto = scopeProtocolFilter.value;

            return list.filter(cat => {
                if (proto === 'api' && !cat.supportsApi) return false;
                if (proto === 'mcp' && !cat.supportsMcp) return false;

                if (!kw) return true;
                const matchCat = (cat.name || '').toLowerCase().includes(kw) ||
                                 (cat.key || '').toLowerCase().includes(kw) ||
                                 (cat.moduleCode || '').toLowerCase().includes(kw) ||
                                 (cat.description || '').toLowerCase().includes(kw);
                if (matchCat) return true;
                const matchRest = (cat.restActions || []).some(a =>
                    (a.scope || '').toLowerCase().includes(kw) ||
                    (a.name || '').toLowerCase().includes(kw) ||
                    (a.description || '').toLowerCase().includes(kw)
                );
                if (matchRest) return true;
                const matchTool = (cat.tools || []).some(t =>
                    (t.name || '').toLowerCase().includes(kw) || (t.description || '').toLowerCase().includes(kw)
                );
                return matchTool;
            });
        });

        // 折叠状态控制
        const isCategoryCollapsed = (key) => collapsedCategories.value.has(key);
        const toggleCategoryCollapse = (key) => {
            if (collapsedCategories.value.has(key)) {
                collapsedCategories.value.delete(key);
            } else {
                collapsedCategories.value.add(key);
            }
        };
        const toggleExpandAll = () => {
            const categories = metaCatalog.value.categories || [];
            if (collapsedCategories.value.size > 0) {
                collapsedCategories.value.clear();
            } else {
                categories.forEach(c => collapsedCategories.value.add(c.key));
            }
        };

        const isScopeCoveredBySelection = (scope) => {
            if (form.selectedScopes.includes('*') || form.selectedScopes.includes(scope)) return true;
            const sepIdx = scope.indexOf(':');
            if (sepIdx > 0 && form.selectedScopes.includes(scope.slice(0, sepIdx))) return true;
            return false;
        };

        const getCategorySelectedRestCount = (cat) => {
            const actions = cat.restActions || [];
            if (actions.length === 0) return form.selectedScopes.includes(cat.moduleCode) ? 1 : 0;
            return actions.filter(a => isScopeCoveredBySelection(a.scope)).length;
        };

        // 统计模块下已勾选工具数
        const getCategorySelectedToolCount = (cat) => {
            if (!cat.tools || cat.tools.length === 0) return 0;
            return cat.tools.filter(t => form.selectedTools.includes(t.name)).length;
        };

        // 分类勾选判定（三态联动：模块+REST动作+MCP工具）
        const isCategoryFullyChecked = (cat) => {
            const restActions = cat.restActions || [];
            const restAll = restActions.length > 0
                ? getCategorySelectedRestCount(cat) === restActions.length
                : form.selectedScopes.includes(cat.moduleCode);
            if (!restAll) return false;
            if (!cat.tools || cat.tools.length === 0) return true;
            return getCategorySelectedToolCount(cat) === cat.tools.length;
        };

        const isCategoryIndeterminate = (cat) => {
            if (isCategoryFullyChecked(cat)) return false;
            const restCount = getCategorySelectedRestCount(cat);
            const toolCount = getCategorySelectedToolCount(cat);
            return restCount > 0 || toolCount > 0;
        };

        const syncGlobalFlags = () => {
            const categories = metaCatalog.value.categories || [];
            const allTools = categories.flatMap(c => (c.tools || []).map(t => t.name));

            form.allScopes = categories.length > 0 && categories.every(c => {
                const restActions = c.restActions || [];
                return restActions.length > 0
                    ? restActions.every(a => isScopeCoveredBySelection(a.scope))
                    : form.selectedScopes.includes(c.moduleCode);
            });
            form.allTools = allTools.length > 0 && allTools.every(t => form.selectedTools.includes(t));
        };

        const toggleRestActionNode = (cat, actionScope) => {
            const actions = (cat.restActions || []).map(a => a.scope);
            const currentlyChecked = isScopeCoveredBySelection(actionScope);
            let nextSelected = new Set(form.selectedScopes);

            if (nextSelected.has(cat.moduleCode)) {
                nextSelected.delete(cat.moduleCode);
                actions.forEach(s => nextSelected.add(s));
            }

            if (currentlyChecked) {
                nextSelected.delete(actionScope);
            } else {
                nextSelected.add(actionScope);
            }

            // 如果该模块下所有二级动作均已勾选，自动合并为整模块代号（保留清洁存储与向前兼容）
            if (actions.length > 0 && actions.every(s => nextSelected.has(s))) {
                actions.forEach(s => nextSelected.delete(s));
                nextSelected.add(cat.moduleCode);
            }

            form.selectedScopes = Array.from(nextSelected);
            syncGlobalFlags();
        };

        // 切换业务分类主节点勾选
        const toggleCategoryNode = (cat) => {
            const isChecked = isCategoryFullyChecked(cat);
            const actions = (cat.restActions || []).map(a => a.scope);
            if (isChecked) {
                // 取消该模块及所有二级 REST 动作，并同步移除其下所有 MCP 工具
                const dropSet = new Set([cat.moduleCode, ...actions]);
                form.selectedScopes = form.selectedScopes.filter(m => !dropSet.has(m));
                if (cat.tools && cat.tools.length > 0) {
                    const toolNames = new Set(cat.tools.map(t => t.name));
                    form.selectedTools = form.selectedTools.filter(t => !toolNames.has(t));
                }
            } else {
                // 开启该整模块授权，移除零碎子作用域后放行整模块与旗下工具
                const dropSet = new Set(actions);
                const next = form.selectedScopes.filter(m => !dropSet.has(m));
                if (!next.includes(cat.moduleCode)) next.push(cat.moduleCode);
                form.selectedScopes = next;
                if (cat.tools && cat.tools.length > 0) {
                    const toolSet = new Set(form.selectedTools);
                    cat.tools.forEach(t => toolSet.add(t.name));
                    form.selectedTools = Array.from(toolSet);
                }
            }
            syncGlobalFlags();
        };

        // 工具叶子节点勾选
        const isToolChecked = (toolName) => {
            return form.selectedTools.includes(toolName);
        };

        const toggleToolNode = (cat, toolName) => {
            const idx = form.selectedTools.indexOf(toolName);
            const toolItem = (cat.tools || []).find(t => t.name === toolName);
            if (idx >= 0) {
                form.selectedTools.splice(idx, 1);
            } else {
                form.selectedTools.push(toolName);
                // 按 MCP 工具所需最小 REST 作用域自动联动激活，避免过度放大整个模块权限
                const neededScope = toolItem?.requiredScope || cat.moduleCode;
                if (!isScopeCoveredBySelection(neededScope)) {
                    form.selectedScopes.push(neededScope);
                }
            }
            syncGlobalFlags();
        };

        // 快捷安全策略预设
        const selectAll = () => {
            const categories = metaCatalog.value.categories || [];
            form.selectedScopes = categories.map(c => c.moduleCode);
            form.selectedTools = categories.flatMap(c => (c.tools || []).map(t => t.name));
            form.allScopes = true;
            form.allTools = true;
            message.success('已应用「全量放行」策略');
        };

        const selectStandardOps = () => {
            const standardModules = ['chat', 'search', 'files', 'sources'];
            form.selectedScopes = [...standardModules];
            const categories = metaCatalog.value.categories || [];
            form.selectedTools = categories
                .filter(c => standardModules.includes(c.moduleCode))
                .flatMap(c => (c.tools || []).map(t => t.name));
            syncGlobalFlags();
            message.success('已应用「知识问答与检索」预设策略');
        };

        const selectAiMultimodalOps = () => {
            form.selectedScopes = ['chat', 'search', 'files:read', 'ocr:read', 'ocr:recognize', 'sources:read'];
            form.selectedTools = (metaCatalog.value.categories || [])
                .filter(c => ['search', 'files', 'ocr', 'sources'].includes(c.moduleCode))
                .flatMap(c => (c.tools || []).filter(t => !t.riskLevel || t.riskLevel !== 'Dangerous').map(t => t.name));
            syncGlobalFlags();
            message.success('已应用「多模态问答 + OCR 识图」预设策略（排除高危写入）');
        };

        const selectReadOnly = () => {
            const categories = metaCatalog.value.categories || [];
            form.selectedScopes = categories
                .flatMap(c => (c.restActions || []).filter(a => a.riskLevel === 'Read').map(a => a.scope));
            form.selectedTools = categories
                .flatMap(c => (c.tools || []).filter(t => t.riskLevel === 'Read').map(t => t.name));
            syncGlobalFlags();
            message.success('已应用「最小只读探测」安全策略（仅 Read 动作与工具）');
        };

        const clearAll = () => {
            form.selectedScopes = [];
            form.selectedTools = [];
            form.allScopes = false;
            form.allTools = false;
            message.info('已清空全部功能模块与工具');
        };

        const applyExpiresPreset = (preset) => {
            form.expiresPreset = preset;
            if (preset === 'never') {
                form.expiresAt = null;
                return;
            }
            if (preset === 'custom') {
                if (!form.expiresAt) {
                    form.expiresAt = Date.now() + 30 * 86400 * 1000;
                }
                return;
            }
            const days = preset === '7d' ? 7 : preset === '30d' ? 30 : 90;
            form.expiresAt = Date.now() + days * 86400 * 1000;
        };

        const openCreateModal = () => {
            isEdit.value = false;
            currentId.value = null;
            form.name = '';
            form.allowApi = true;
            form.allowMcp = true;
            form.allScopes = true;
            const categories = metaCatalog.value.categories || [];
            form.selectedScopes = categories.map(m => m.moduleCode);
            form.allTools = true;
            form.selectedTools = categories.flatMap(c => (c.tools || []).map(t => t.name));
            form.expiresPreset = 'never';
            form.expiresAt = null;
            form.sourceScopeMode = 'all';
            form.selectedKnowledgeBases = (metaCatalog.value.knowledgeBases || []).map(k => k.id);
            form.selectedSources = (metaCatalog.value.sources || []).map(s => s.name);

            collapsedCategories.value.clear();
            scopeSearchKeyword.value = '';
            scopeProtocolFilter.value = 'all';
            showModal.value = true;
        };

        const openEditModal = (row) => {
            isEdit.value = true;
            currentId.value = row.id;
            form.name = row.name;
            form.allowApi = row.allowApi;
            form.allowMcp = row.allowMcp;

            const categories = metaCatalog.value.categories || [];
            const allCatModules = categories.map(m => m.moduleCode);
            const allCatTools = categories.flatMap(c => (c.tools || []).map(t => t.name));

            const scopes = parseJsonArray(row.allowedScopes);
            if (scopes.includes('*') || scopes.length === 0) {
                form.allScopes = true;
                form.selectedScopes = [...allCatModules];
            } else {
                form.allScopes = false;
                form.selectedScopes = scopes;
            }

            const tools = parseJsonArray(row.allowedMcpTools);
            if (tools.includes('*') || tools.length === 0) {
                form.allTools = true;
                form.selectedTools = [...allCatTools];
            } else {
                form.allTools = false;
                form.selectedTools = tools;
            }
            syncGlobalFlags();

            if (row.expiresAt) {
                form.expiresPreset = 'custom';
                form.expiresAt = new Date(row.expiresAt).getTime();
            } else {
                form.expiresPreset = 'never';
                form.expiresAt = null;
            }

            form.sourceScopeMode = row.sourceScopeMode || 'all';
            const kbIds = parseJsonArray(row.allowedKnowledgeBaseIds);
            form.selectedKnowledgeBases = kbIds.length > 0 ? kbIds : (metaCatalog.value.knowledgeBases || []).map(k => k.id);
            const sources = parseJsonArray(row.allowedSources);
            form.selectedSources = sources.length > 0 ? sources : (metaCatalog.value.sources || []).map(s => s.name);

            collapsedCategories.value.clear();
            scopeSearchKeyword.value = '';
            scopeProtocolFilter.value = 'all';
            showModal.value = true;
        };

        const handleSave = async () => {
            if (!form.name.trim()) {
                message.warning('请输入 API Key 名称');
                return;
            }
            if (!form.allowApi && !form.allowMcp) {
                message.warning('请至少开启一种通道（REST API 或 MCP 协议）');
                return;
            }
            if (form.selectedScopes.length === 0) {
                message.warning('请至少勾选一个业务功能模块或二级权限作用域');
                return;
            }

            submitting.value = true;
            try {
                const payload = {
                    name: form.name.trim(),
                    allowApi: form.allowApi,
                    allowMcp: form.allowMcp,
                    allowedScopes: form.allScopes ? '["*"]' : JSON.stringify(form.selectedScopes),
                    allowedMcpTools: form.allTools ? '["*"]' : JSON.stringify(form.selectedTools),
                    expiresAt: form.expiresPreset === 'never' || !form.expiresAt ? null : new Date(form.expiresAt).toISOString(),
                    sourceScopeMode: form.sourceScopeMode,
                    allowedKnowledgeBaseIds: form.sourceScopeMode === 'all' ? '[]' : JSON.stringify(form.selectedKnowledgeBases),
                    allowedSources: form.sourceScopeMode === 'all' ? '[]' : JSON.stringify(form.selectedSources)
                };

                if (isEdit.value) {
                    await apiKeysApi.update(currentId.value, payload);
                    message.success('API Key 权限已更新');
                    showModal.value = false;
                    await loadKeys();
                } else {
                    const res = await apiKeysApi.create(payload);
                    showModal.value = false;
                    await loadKeys();

                    // 展示一次性明文弹窗
                    createdSecret.name = res.data.entity?.name || form.name;
                    createdSecret.rawKey = res.data.rawKey;
                    createdSecret.keyPrefix = res.data.entity?.keyPrefix || '';
                    showSecretModal.value = true;
                }
            } catch (err) {
                message.error(err.response?.data?.error || err.message || '保存 API Key 失败');
            } finally {
                submitting.value = false;
            }
        };

        const handleToggle = async (row) => {
            try {
                const nextState = !row.isEnabled;
                await apiKeysApi.toggle(row.id, nextState);
                message.success(nextState ? `已启用「${row.name}」` : `已停用「${row.name}」`);
                await loadKeys();
            } catch (err) {
                message.error(err.response?.data?.error || err.message || '切换状态失败');
            }
        };

        const handleDelete = async (row) => {
            try {
                await apiKeysApi.delete(row.id);
                message.success(`已删除 API Key「${row.name}」`);
                await loadKeys();
            } catch (err) {
                message.error(err.response?.data?.error || err.message || '删除失败');
            }
        };

        const copyToClipboard = async (text) => {
            try {
                await navigator.clipboard.writeText(text);
                message.success('已复制到剪贴板！');
            } catch {
                message.error('复制失败，请手动长按或选中文本复制');
            }
        };

        const openGuide = (keyText) => {
            guideKey.value = keyText || createdSecret.rawKey || 'rag_live_xxxxxxxx';
            showGuideModal.value = true;
        };

        const isDesktopOrigin = computed(() => window.location.protocol === 'app:');

        const mcpConfigJson = computed(() => {
            const host = isDesktopOrigin.value
                ? `http://127.0.0.1:${configuredServicePort.value || 7897}`
                : window.location.origin;
            return JSON.stringify({
                mcpServers: {
                    "ReferenceRAG": {
                        type: "streamableHttp",
                        url: `${host}/api/mcp`,
                        headers: {
                            Authorization: `Bearer ${guideKey.value}`
                        }
                    }
                }
            }, null, 2);
        });

        const scopeLabelMap = computed(() => {
            const map = new Map();
            for (const c of (metaCatalog.value.categories || [])) {
                map.set(c.moduleCode, c.name);
                for (const a of (c.restActions || [])) {
                    map.set(a.scope, `${a.scope} (${a.name})`);
                }
            }
            return map;
        });

        const formatScopeTag = (scope) => {
            const label = scopeLabelMap.value.get(scope);
            if (!label) return scope;
            if (scope.includes(':')) return scope;
            const shortName = label.replace(/\s*\([^)]*\)$/, '');
            return shortName;
        };

        const columns = [
            {
                title: '名称',
                key: 'name',
                width: 165,
                render: (row) => h('div', { style: { fontWeight: '600' } }, row.name)
            },
            {
                title: '密钥前缀',
                key: 'keyPrefix',
                width: 145,
                render: (row) => h(NTag, { type: 'default', size: 'small', style: { fontFamily: 'monospace' } }, {
                    default: () => `${row.keyPrefix}...`
                })
            },
            {
                title: '通道权限',
                key: 'channels',
                width: 120,
                render: (row) => h(NSpace, { size: 'small' }, {
                    default: () => [
                        h(NTag, { type: row.allowApi ? 'success' : 'default', size: 'small' }, { default: () => 'API' }),
                        h(NTag, { type: row.allowMcp ? 'info' : 'default', size: 'small' }, { default: () => 'MCP' })
                    ]
                })
            },
            {
                title: '业务功能模块与动作',
                key: 'allowedScopes',
                ellipsis: { tooltip: true },
                render: (row) => {
                    const scopes = parseJsonArray(row.allowedScopes);
                    if (scopes.includes('*') || scopes.length === 0) {
                        return h(NTag, { type: 'primary', size: 'small' }, { default: () => '全模块放行 (*)' });
                    }
                    return h(NSpace, { size: 'small', wrap: true }, {
                        default: () => scopes.map(s => {
                            const isFine = s.includes(':');
                            const isOcr = s === 'ocr' || s.startsWith('ocr:');
                            return h(NTag, {
                                size: 'small',
                                type: isOcr ? 'info' : 'default',
                                secondary: true,
                                title: scopeLabelMap.value.get(s) || s
                            }, { default: () => isFine ? s : formatScopeTag(s) });
                        })
                    });
                }
            },
            {
                title: 'MCP 工具范围',
                key: 'allowedMcpTools',
                width: 130,
                render: (row) => {
                    if (!row.allowMcp) {
                        return h(NTag, { type: 'default', size: 'small' }, { default: () => '未开启 MCP' });
                    }
                    const tools = parseJsonArray(row.allowedMcpTools);
                    if (tools.includes('*') || tools.length === 0) {
                        return h(NTag, { type: 'info', size: 'small' }, { default: () => '全部工具 (*)' });
                    }
                    return h(NTag, { type: 'info', size: 'small', secondary: true }, { default: () => `已选 ${tools.length} 个工具` });
                }
            },
            {
                title: '知识库/源范围',
                key: 'sourceScopeMode',
                width: 165,
                render: (row) => {
                    if (row.sourceScopeMode === 'all') {
                        return h(NTag, { type: 'success', size: 'small', secondary: true }, { default: () => '全部知识库/源 (*)' });
                    }
                    const kbs = parseJsonArray(row.allowedKnowledgeBaseIds);
                    const sources = parseJsonArray(row.allowedSources);
                    return h(NSpace, { size: 'small' }, {
                        default: () => [
                            h(NTag, { type: 'primary', size: 'small' }, { default: () => `知识库: ${kbs.length} 个` }),
                            sources.length > 0 ? h(NTag, { type: 'warning', size: 'small' }, { default: () => `源: ${sources.length} 个` }) : null
                        ].filter(Boolean)
                    });
                }
            },
            {
                title: '状态与有效期',
                key: 'isEnabled',
                width: 155,
                render: (row) => {
                    const isExpired = Boolean(row.expiresAt && new Date(row.expiresAt).getTime() < Date.now());
                    return h(NSpace, { size: 4, align: 'center' }, {
                        default: () => [
                            h(NTag, { type: row.isEnabled && !isExpired ? 'success' : 'error', size: 'small' }, {
                                default: () => !row.isEnabled ? '禁用' : (isExpired ? '已过期' : '启用')
                            }),
                            h(NText, { depth: 3, style: { fontSize: '11px' } }, {
                                default: () => row.expiresAt ? new Date(row.expiresAt).toLocaleDateString('zh-CN') : '永久'
                            })
                        ]
                    });
                }
            },
            {
                title: '最后使用',
                key: 'lastUsedAt',
                width: 155,
                render: (row) => row.lastUsedAt ? new Date(row.lastUsedAt).toLocaleString('zh-CN') : '从未'
            },
            {
                title: '操作',
                key: 'actions',
                width: 215,
                render: (row) => h(NSpace, { size: 'small' }, {
                    default: () => [
                        h(NButton, { size: 'small', onClick: () => openEditModal(row) }, { default: () => '编辑' }),
                        h(NButton, {
                            size: 'small',
                            type: row.isEnabled ? 'warning' : 'success',
                            onClick: () => handleToggle(row)
                        }, { default: () => row.isEnabled ? '停用' : '启用' }),
                        h(NPopconfirm, {
                            onPositiveClick: () => handleDelete(row)
                        }, {
                            trigger: () => h(NButton, { size: 'small', type: 'error', secondary: true }, { default: () => '删除' }),
                            default: () => `确定要彻底删除 API Key「${row.name}」吗？删除后不可恢复。`
                        })
                    ]
                })
            }
        ];

        onMounted(async () => {
            await loadCatalog();
            await loadKeys();
        });

        const __returned__ = {
            isMobile, keys, loading, metaCatalog, catalogDriftWarning, configuredServicePort, isDesktopOrigin,
            showModal, isEdit, submitting, form, kbLabel,
            showSecretModal, createdSecret, showGuideModal, guideKey, mcpConfigJson,
            columns, loadKeys, openCreateModal, openEditModal, handleSave, handleToggle,
            handleDelete, copyToClipboard, openGuide, applyExpiresPreset,
            // 统一树状矩阵状态与操作方法
            filteredCategories, isCategoryCollapsed, toggleCategoryCollapse, toggleExpandAll,
            isCategoryFullyChecked, isCategoryIndeterminate, toggleCategoryNode,
            isScopeCoveredBySelection, getCategorySelectedRestCount, toggleRestActionNode,
            getCategorySelectedToolCount, isToolChecked, toggleToolNode,
            selectAll, selectStandardOps, selectAiMultimodalOps, selectReadOnly, clearAll,
            scopeSearchKeyword, scopeProtocolFilter
        };
        return __returned__;
    }
});

component.template = `
  <n-space vertical :size="20">
    <n-card title="🔑 API Key 授权管理">
      <template #header-extra>
        <n-space align="center">
          <n-tag v-if="metaCatalog.serverVersion" size="small" secondary type="info">
            目录 v{{ metaCatalog.serverVersion }} ({{ metaCatalog.catalogDigest }})
          </n-tag>
          <n-button type="primary" @click="openCreateModal">
            新建 API Key
          </n-button>
          <n-button size="small" :loading="loading" @click="loadKeys">
            刷新
          </n-button>
        </n-space>
      </template>

      <n-alert v-if="catalogDriftWarning" type="warning" title="前后端目录版本不一致警告" style="margin-bottom: 14px;">
        {{ catalogDriftWarning }}
      </n-alert>

      <n-text depth="3" style="display: block; margin-bottom: 16px;">
        为第三方应用、AI Agent（如 Cursor、Claude Desktop、Dify）及内部系统分配独立的细粒度访问凭证，支持 REST API 二级动作与 MCP 协议功能模块化统一授权、有效期控制与数据源分流。
      </n-text>

      <div v-if="isMobile" style="display: flex; flex-direction: column; gap: 10px">
        <div
          v-for="row in keys"
          :key="row.id"
          style="border: 1px solid rgba(128,128,128,0.2); border-radius: 6px; padding: 10px; display: flex; flex-direction: column; gap: 8px"
        >
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 8px">
            <n-text strong style="font-size: 14px">{{ row.name }}</n-text>
            <n-tag size="tiny" :type="row.isEnabled ? 'success' : 'error'">{{ row.isEnabled ? '启用' : '停用' }}</n-tag>
          </div>
          <div style="font-size: 12px; opacity: 0.75">前缀: <code>{{ row.keyPrefix }}...</code></div>
          <n-space :size="6">
            <n-button size="tiny" secondary @click="openGuide(row)">接入指南</n-button>
            <n-button size="tiny" type="primary" secondary @click="openEditModal(row)">编辑权限</n-button>
            <n-button size="tiny" secondary @click="handleToggle(row)">{{ row.isEnabled ? '停用' : '启用' }}</n-button>
            <n-popconfirm @positive-click="handleDelete(row)">
              <template #trigger>
                <n-button size="tiny" type="error" secondary>删除</n-button>
              </template>
              确定要彻底删除 API Key「{{ row.name }}」吗？
            </n-popconfirm>
          </n-space>
        </div>
      </div>
      <n-data-table
        v-else
        :columns="columns"
        :scroll-x="1360"
        :data="keys"
        :loading="loading"
        :bordered="false"
        :row-key="(row) => row.id"
      />
    </n-card>

    <!-- 新建 / 编辑弹窗 -->
    <n-modal
      v-model:show="showModal"
      preset="card"
      :title="isEdit ? '编辑 API Key 权限' : '新建 API Key'"
      style="width: 860px; max-width: 92vw;"
    >
      <n-space vertical :size="16">
        <n-form label-placement="left" label-width="120">
          <n-form-item label="密钥名称" required>
            <n-input v-model:value="form.name" placeholder="例如: Cursor 团队协作、客服问答 Agent" />
          </n-form-item>

          <n-form-item label="有效期控制">
            <n-space vertical :size="8" style="width: 100%;">
              <n-radio-group :value="form.expiresPreset" size="small" @update:value="applyExpiresPreset">
                <n-radio-button value="never">永久有效</n-radio-button>
                <n-radio-button value="7d">7 天</n-radio-button>
                <n-radio-button value="30d">30 天</n-radio-button>
                <n-radio-button value="90d">90 天</n-radio-button>
                <n-radio-button value="custom">自定义日期</n-radio-button>
              </n-radio-group>
              <n-date-picker
                v-if="form.expiresPreset !== 'never'"
                v-model:value="form.expiresAt"
                type="datetime"
                clearable
                size="small"
                placeholder="选择具体失效时间"
                style="max-width: 280px;"
                @update:value="() => { form.expiresPreset = form.expiresAt ? 'custom' : 'never'; }"
              />
            </n-space>
          </n-form-item>

          <n-form-item label="协议通道控制" required>
            <n-space>
              <n-checkbox v-model:checked="form.allowApi">
                REST API (允许 HTTP 业务接口与流式对话)
              </n-checkbox>
              <n-checkbox v-model:checked="form.allowMcp">
                MCP 协议 (允许 AI Agent 工具调用与动态投影)
              </n-checkbox>
            </n-space>
          </n-form-item>

          <!-- 统一业务模块与 MCP 工具树状授权矩阵 (对齐 WebToolForLinux 规范) -->
          <n-form-item label="业务与MCP权限" required>
            <div style="width: 100%; border: 1px solid rgba(128,128,128,0.2); border-radius: 8px; padding: 12px; background: rgba(128,128,128,0.03);">
              <!-- 头部工具栏与策略预设 -->
              <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 10px; flex-wrap: wrap; gap: 8px;">
                <div>
                  <span style="font-weight: 600; font-size: 13px;">功能模块、REST 动作与 MCP 工具树</span>
                  <n-text depth="3" style="font-size: 11px; margin-left: 8px;">
                    (勾选模块全权放行，展开后可按 HTTP 动作与 MCP 工具最小权限微调)
                  </n-text>
                </div>
                <n-space size="small">
                  <n-button size="tiny" quaternary type="primary" @click="selectAll">全选全部</n-button>
                  <n-button size="tiny" quaternary type="info" @click="selectStandardOps">标准问答检索</n-button>
                  <n-button size="tiny" quaternary type="success" @click="selectAiMultimodalOps">问答 + OCR 识图</n-button>
                  <n-button size="tiny" quaternary type="warning" @click="selectReadOnly">只读探测</n-button>
                  <n-button size="tiny" quaternary type="error" @click="clearAll">清空</n-button>
                  <n-button size="tiny" quaternary @click="toggleExpandAll">展开/折叠</n-button>
                </n-space>
              </div>

              <n-alert v-if="catalogDriftWarning" type="warning" size="small" style="margin-bottom: 10px;">
                {{ catalogDriftWarning }}
              </n-alert>

              <!-- 搜索与协议过滤器 -->
              <div style="display: flex; gap: 8px; margin-bottom: 12px; align-items: center;">
                <n-input
                  v-model:value="scopeSearchKeyword"
                  placeholder="搜索模块名称、#code、REST Scope 或 MCP 工具名..."
                  size="small"
                  clearable
                  style="flex: 1;"
                />
                <n-radio-group v-model:value="scopeProtocolFilter" size="small">
                  <n-radio-button value="all">全部</n-radio-button>
                  <n-radio-button value="api">仅 API</n-radio-button>
                  <n-radio-button value="mcp">仅 MCP</n-radio-button>
                </n-radio-group>
              </div>

              <!-- 树状卡片滚动容器 -->
              <div style="max-height: 380px; overflow-y: auto; display: flex; flex-direction: column; gap: 8px; padding-right: 4px;">
                <div v-if="filteredCategories.length === 0" style="text-align: center; padding: 24px; color: #888; font-size: 12px;">
                  未匹配到符合条件的业务模块或 MCP 工具
                </div>

                <!-- 模块级卡片 (父节点) -->
                <div
                  v-for="cat in filteredCategories"
                  :key="cat.key"
                  style="border: 1px solid rgba(128,128,128,0.18); border-radius: 6px; overflow: hidden; background: rgba(128,128,128,0.04); flex-shrink: 0;"
                >
                  <!-- 模块头部 -->
                  <div
                    style="display: flex; justify-content: space-between; align-items: center; padding: 10px 12px; min-height: 44px; background: rgba(128,128,128,0.06); cursor: pointer; user-select: none;"
                    @click="toggleCategoryCollapse(cat.key)"
                  >
                    <div style="display: flex; align-items: center; gap: 8px; flex: 1; min-width: 0;">
                      <span style="font-size: 11px; color: #888; width: 14px; text-align: center; flex-shrink: 0;">
                        {{ isCategoryCollapsed(cat.key) ? '▶' : '▼' }}
                      </span>
                      <n-checkbox
                        :checked="isCategoryFullyChecked(cat)"
                        :indeterminate="isCategoryIndeterminate(cat)"
                        @click.stop
                        @update:checked="() => toggleCategoryNode(cat)"
                        style="flex-shrink: 0;"
                      />
                      <div style="flex: 1; min-width: 0;">
                        <span style="font-weight: 600; font-size: 13px;">{{ cat.name }}</span>
                        <span style="font-family: monospace; font-size: 11px; margin-left: 6px; color: #18a058;">#{{ cat.moduleCode }}</span>
                        <n-text depth="3" style="font-size: 11px; margin-left: 8px; display: inline-block;">{{ cat.description }}</n-text>
                      </div>
                    </div>

                    <!-- 通道标记与计数 -->
                    <n-space size="small" align="center" style="flex-shrink: 0; margin-left: 12px;" @click.stop>
                      <n-tag v-if="cat.supportsApi" size="tiny" type="success" secondary>REST API</n-tag>
                      <n-tag v-if="cat.restActions && cat.restActions.length > 0" size="tiny" :bordered="false">
                        {{ getCategorySelectedRestCount(cat) }} / {{ cat.restActions.length }} 动作
                      </n-tag>
                      <n-tag v-if="cat.supportsMcp" size="tiny" type="info" secondary>MCP</n-tag>
                      <n-tag v-if="cat.tools && cat.tools.length > 0" size="tiny" :bordered="false">
                        {{ getCategorySelectedToolCount(cat) }} / {{ cat.tools.length }} 工具
                      </n-tag>
                    </n-space>
                  </div>

                  <!-- 二级细粒度权限列表：REST API 动作 + MCP 叶子工具 (展开展示) -->
                  <div
                    v-if="!isCategoryCollapsed(cat.key) && ((cat.restActions && cat.restActions.length > 0) || (cat.tools && cat.tools.length > 0))"
                    style="padding: 10px; display: flex; flex-direction: column; gap: 10px; background: rgba(0,0,0,0.08); border-top: 1px solid rgba(128,128,128,0.12);"
                  >
                    <div v-if="cat.restActions && cat.restActions.length > 0">
                      <div style="font-size: 11px; font-weight: 600; opacity: 0.78; margin-bottom: 6px;">HTTP REST 二级动作作用域</div>
                      <div style="display: grid; grid-template-columns: repeat(auto-fill, minmax(320px, 1fr)); gap: 8px;">
                        <div
                          v-for="act in cat.restActions"
                          :key="act.scope"
                          style="border: 1px solid rgba(24,160,88,0.22); border-radius: 6px; padding: 8px 10px; background: rgba(24,160,88,0.05); display: flex; align-items: flex-start; gap: 8px; cursor: pointer;"
                          @click="toggleRestActionNode(cat, act.scope)"
                        >
                          <n-checkbox
                            :checked="isScopeCoveredBySelection(act.scope)"
                            @click.stop
                            @update:checked="() => toggleRestActionNode(cat, act.scope)"
                            style="margin-top: 2px;"
                          />
                          <div style="flex: 1; min-width: 0;">
                            <div style="display: flex; justify-content: space-between; align-items: center; gap: 6px;">
                              <span style="font-family: monospace; font-weight: 600; font-size: 12px; color: #18a058; word-break: break-all;">
                                {{ act.scope }}
                              </span>
                              <n-tag
                                size="tiny"
                                :type="act.riskLevel === 'Read' ? 'success' : (act.riskLevel === 'Execute' ? 'info' : 'error')"
                                secondary
                              >
                                {{ act.riskLevel === 'Read' ? '只读' : (act.riskLevel === 'Execute' ? '执行' : '高危写删') }}
                              </n-tag>
                            </div>
                            <div style="font-size: 12px; font-weight: 500; margin-top: 2px;">{{ act.name }}</div>
                            <n-text depth="3" style="font-size: 11px; line-height: 1.3; display: block; margin-top: 2px;">
                              {{ act.description }}
                            </n-text>
                          </div>
                        </div>
                      </div>
                    </div>

                    <div v-if="cat.tools && cat.tools.length > 0">
                      <div style="font-size: 11px; font-weight: 600; opacity: 0.78; margin-bottom: 6px;">MCP 协议工具明细</div>
                      <div style="display: grid; grid-template-columns: repeat(auto-fill, minmax(320px, 1fr)); gap: 8px;">
                        <div
                          v-for="t in cat.tools"
                          :key="t.name"
                          style="border: 1px solid rgba(128,128,128,0.15); border-radius: 6px; padding: 8px 10px; background: rgba(128,128,128,0.05); display: flex; align-items: flex-start; gap: 8px; cursor: pointer;"
                          @click="toggleToolNode(cat, t.name)"
                        >
                      <n-checkbox
                        :checked="isToolChecked(t.name)"
                        @click.stop
                        @update:checked="() => toggleToolNode(cat, t.name)"
                        style="margin-top: 2px;"
                      />
                      <div style="flex: 1; min-width: 0;">
                        <div style="display: flex; justify-content: space-between; align-items: center; gap: 6px;">
                          <span style="font-family: monospace; font-weight: 600; font-size: 12px; color: #2080f0; word-break: break-all;">
                            {{ t.name }}
                          </span>
                          <n-tag
                            size="tiny"
                            :type="t.riskLevel === 'Read' ? 'success' : (t.riskLevel === 'Execute' ? 'info' : 'warning')"
                            secondary
                          >
                            {{ t.riskLevel === 'Read' ? '只读' : (t.riskLevel === 'Execute' ? '执行' : '高危') }}
                          </n-tag>
                        </div>
                        <n-text depth="3" style="font-size: 11px; line-height: 1.3; display: block; margin-top: 3px;">
                          {{ t.description }}
                        </n-text>
                      </div>
                    </div>
                  </div>
                </div>
              </div>
            </div>
          </div>
        </div>
      </n-form-item>

          <!-- 知识库与数据源访问隔离 -->
          <n-form-item label="知识库与数据源隔离" required>
            <n-space vertical :size="8" style="width: 100%;">
              <n-radio-group v-model:value="form.sourceScopeMode">
                <n-space>
                  <n-radio value="all">
                    全部知识库与源 (允许全局跨库无限制检索与问答)
                  </n-radio>
                  <n-radio value="custom">
                    限制特定知识库/源 (最小权限原则，仅允许检索勾选项)
                  </n-radio>
                </n-space>
              </n-radio-group>

              <div v-if="form.sourceScopeMode === 'custom'" style="background: rgba(128,128,128,0.06); padding: 12px; border-radius: 6px; margin-top: 8px;">
                <div v-if="metaCatalog.knowledgeBases && metaCatalog.knowledgeBases.length > 0" style="margin-bottom: 12px;">
                  <div style="font-weight: 600; margin-bottom: 6px; font-size: 13px;">📚 授权知识库（物理库隔离）：</div>
                  <n-checkbox-group v-model:value="form.selectedKnowledgeBases">
                    <n-space vertical :size="6">
                      <n-checkbox v-for="kb in metaCatalog.knowledgeBases" :key="'kb:' + kb.id" :value="kb.id">
                        <span style="font-weight: 500;">📚 {{ kb.name }}</span>
                        <span style="font-family: monospace; font-size: 11px; margin-left: 6px; color: #18a058;">#{{ kb.id }}</span>
                        <n-text depth="3" style="margin-left: 8px; font-size: 12px;">({{ kbLabel(kb) }})</n-text>
                      </n-checkbox>
                    </n-space>
                  </n-checkbox-group>
                </div>

                <div v-if="metaCatalog.sources && metaCatalog.sources.length > 0">
                  <div style="font-weight: 600; margin-bottom: 6px; font-size: 13px;">📁 授权底层数据源：</div>
                  <n-checkbox-group v-model:value="form.selectedSources">
                    <n-space vertical :size="6">
                      <n-checkbox v-for="s in metaCatalog.sources" :key="s.name" :value="s.name">
                        <span style="font-weight: 500;">📁 {{ s.name }}</span>
                        <n-text depth="3" style="margin-left: 8px; font-size: 12px;">({{ s.path }})</n-text>
                      </n-checkbox>
                    </n-space>
                  </n-checkbox-group>
                </div>
              </div>
            </n-space>
          </n-form-item>
        </n-form>

        <n-space justify="end">
          <n-button @click="showModal = false">取消</n-button>
          <n-button type="primary" :loading="submitting" @click="handleSave">
            {{ isEdit ? '保存更改' : '立即创建' }}
          </n-button>
        </n-space>
      </n-space>
    </n-modal>

    <!-- 新建成功一次性明文展示弹窗 -->
    <n-modal
      v-model:show="showSecretModal"
      preset="card"
      title="🎉 API Key 创建成功"
      style="width: 650px; max-width: 90vw;"
      :mask-closable="false"
    >
      <n-space vertical :size="16">
        <n-alert type="warning" title="重要密码学安全提示">
          出于最高安全标准，服务端仅保存加盐哈希，<strong>此明文密钥仅在本次创建时展示一次</strong>。关闭窗口后将无法再次找回，请立即复制并妥善保管！
        </n-alert>

        <n-descriptions label-placement="left" :column="1" bordered size="small">
          <n-descriptions-item label="密钥名称">
            <strong>{{ createdSecret.name }}</strong>
          </n-descriptions-item>
          <n-descriptions-item label="明文密钥">
            <n-space align="center">
              <span style="font-family: monospace; font-weight: 600; color: #18a058; word-break: break-all;">
                {{ createdSecret.rawKey }}
              </span>
              <n-button size="small" type="primary" @click="copyToClipboard(createdSecret.rawKey)">
                一键复制
              </n-button>
            </n-space>
          </n-descriptions-item>
        </n-descriptions>

        <n-space justify="space-between" align="center">
          <n-button type="info" secondary @click="openGuide(createdSecret.rawKey)">
            查看 Claude Desktop / Cursor 接入配置
          </n-button>
          <n-button type="primary" @click="showSecretModal = false">
            我已妥善保存，关闭窗口
          </n-button>
        </n-space>
      </n-space>
    </n-modal>

    <!-- Agent 客户端配置生成器弹窗 -->
    <n-modal
      v-model:show="showGuideModal"
      preset="card"
      title="🤖 AI Agent / 客户端接入指南"
      style="width: 700px; max-width: 90vw;"
    >
      <n-space vertical :size="16">
        <n-alert v-if="isDesktopOrigin" type="info" size="small">
          桌面端已自动替换为本地 HTTP 服务端口 (<code>127.0.0.1:{{ configuredServicePort }}</code>)。若外部 Agent 需连入，请确认已在桌面端设置中开启本地 HTTP 服务或携带 <code>--serve-http</code> 启动。
        </n-alert>
        <n-text>
          将下方 JSON 配置复制并粘贴到 <code>claude_desktop_config.json</code> 或 Cursor 的 MCP 配置文件中即可完成接入：
        </n-text>

        <n-input
          type="textarea"
          :value="mcpConfigJson"
          readonly
          :autosize="{ minRows: 8, maxRows: 12 }"
          style="font-family: monospace; font-size: 13px;"
        />

        <n-space justify="end">
          <n-button type="primary" @click="copyToClipboard(mcpConfigJson)">
            复制配置代码
          </n-button>
        </n-space>
      </n-space>
    </n-modal>
  </n-space>
`;

export default component;
