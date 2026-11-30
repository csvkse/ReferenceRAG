import { defineComponent as _defineComponent, ref, reactive, computed, onMounted, h } from 'vue';
import {
    NCard, NSpace, NButton, NTag, NDataTable, NModal, NForm, NFormItem,
    NInput, NInputNumber, NSelect, NCheckbox, NCheckboxGroup, NSwitch, NAlert,
    NText, NTabs, NTabPane, NPopconfirm, NEmpty, NSpin, useMessage
} from 'naive-ui';
import { nerCurationApi, knowledgeBasesApi } from '/app/api/index.js';

const RULE_TYPE_OPTIONS = [
    { label: '停用词屏蔽 (stopword)', value: 'stopword' },
    { label: '白名单专名 (whitelist)', value: 'whitelist' },
    { label: '别名归并 (alias)', value: 'alias' },
    { label: '类型修正 (type_fix)', value: 'type_fix' },
    { label: '不可拆分 (no_split)', value: 'no_split' },
    { label: '不可合并 (no_merge)', value: 'no_merge' },
    { label: '强制拆词 (force_split)', value: 'force_split' },
    { label: '词缀剥离 (affix_trim)', value: 'affix_trim' }
];

const CHANNEL_OPTIONS = [
    { label: 'FTS5 索引 (fts)', value: 'fts' },
    { label: '知识图谱 (graph)', value: 'graph' },
    { label: '阅读器标注 (reader)', value: 'reader' },
    { label: '查询扩展 (query)', value: 'query' }
];

const ENTITY_TYPE_OPTIONS = [
    { label: '人物 (person)', value: 'person' },
    { label: '地点 (location)', value: 'location' },
    { label: '机构/组织 (org)', value: 'org' },
    { label: '专名/术语 (term)', value: 'term' }
];

const STATUS_TAG_TYPE = {
    active: 'success',
    shadowed: 'warning',
    conflict_blocked: 'error',
    disabled: 'default'
};

const component = /*@__PURE__*/ _defineComponent({
    name: 'NerCuration',
    components: {
        NCard, NSpace, NButton, NTag, NDataTable, NModal, NForm, NFormItem,
        NInput, NInputNumber, NSelect, NCheckbox, NCheckboxGroup, NSwitch, NAlert,
        NText, NTabs, NTabPane, NPopconfirm, NEmpty, NSpin
    },
    setup() {
        const message = useMessage();
        const activeTab = ref('rules');
        const loading = ref(false);
        const groups = ref([]);
        const selectedGroupId = ref('');
        const rules = ref([]);
        const checkedRuleIds = ref([]);
        const knowledgeBases = ref([]);
        const providers = ref([]);
        const channelBindings = ref([]);

        // Modals
        const showGroupModal = ref(false);
        const groupForm = reactive({
            id: '',
            name: '',
            description: '',
            priority: 100,
            isEnabled: true,
            channels: ['fts', 'graph', 'reader', 'query'],
            targetProviders: []
        });

        const showRuleModal = ref(false);
        const ruleForm = reactive({
            ruleType: 'stopword',
            patternText: '',
            target: '',
            entityType: 'term',
            priority: 100,
            isEnabled: true
        });

        const showBindingModal = ref(false);
        const bindingForm = reactive({
            scopeType: 'global',
            kbIds: [],
            docText: ''
        });

        const moveTargetGroupId = ref('');
        const applyKbId = ref('');
        const applying = ref(false);

        // Compile preview
        const showCompileModal = ref(false);
        const compileLoading = ref(false);
        const compileResult = ref(null);
        const compileParams = reactive({
            channel: 'graph',
            kbId: null,
            documentId: '',
            providerId: 'jieba'
        });

        // Channel-provider quick add
        const cpForm = reactive({
            id: null,
            channel: 'graph',
            kbId: null,
            providerId: 'jieba',
            fallbackProviderId: 'jieba',
            isEnabled: true
        });
        const warmingProviderId = ref('');

        // Playground & Benchmark
        const pgForm = reactive({
            text: '张三丰在武当山创立了太极拳，并与明教教主张无忌切磋武艺。然而，因此我们必须注意。\n清华大学人工智能研究院在北京发布了新一代大模型。',
            channel: 'graph',
            kbId: null,
            providerIds: ['jieba', 'onnx', 'cascade']
        });
        const pgLoading = ref(false);
        const pgResult = ref(null);

        const bmForm = reactive({
            text: '张三丰在武当山创立了太极拳，张无忌在光明顶力战六大门派。清华大学人工智能研究院在北京发布研究成果。',
            channel: 'graph',
            kbId: null,
            providerIds: ['jieba', 'onnx', 'cascade'],
            groundTruthText: '张三丰\n武当山\n太极拳\n张无忌\n光明顶\n清华大学\n北京'
        });
        const bmLoading = ref(false);
        const bmResult = ref(null);

        const selectedGroup = computed(() =>
            groups.value.find(g => g.id === selectedGroupId.value) || null
        );

        const presets = ref([]);
        const pgPresetId = ref(null);
        const bmPresetId = ref(null);
        const pgEntityFilter = ref('');
        const corpusKbId = ref(null);
        const loadingCorpus = ref(false);

        const kbOptions = computed(() =>
            (Array.isArray(knowledgeBases.value) ? knowledgeBases.value : []).map(k => ({
                label: `${k.name || k.Name || k.id || k.Id} (${k.id || k.Id})`,
                value: k.id || k.Id
            }))
        );

        const presetOptions = computed(() =>
            (Array.isArray(presets.value) ? presets.value : []).map(p => ({
                label: `[${p.category}] ${p.name} (${p.charCount}字)`,
                value: p.id
            }))
        );

        const providerOptions = computed(() =>
            (Array.isArray(providers.value) ? providers.value : []).map(p => ({ label: `${p.displayName} [${p.providerId}]`, value: p.providerId }))
        );

        const unwrap = (r) => (r && r.data !== undefined ? r.data : r);

        async function loadAll() {
            loading.value = true;
            try {
                const [grpRaw, provRaw, kbRaw, presetRaw] = await Promise.all([
                    nerCurationApi.getGroups(),
                    nerCurationApi.getProviders(),
                    knowledgeBasesApi.getAll().catch(() => ({ data: [] })),
                    nerCurationApi.getPresets().catch(() => ({ data: [] }))
                ]);
                const grpRes = unwrap(grpRaw);
                const provRes = unwrap(provRaw);
                const kbRes = unwrap(kbRaw);
                const presetRes = unwrap(presetRaw);
                presets.value = Array.isArray(presetRes) ? presetRes : [];
                groups.value = Array.isArray(grpRes) ? grpRes : [];
                providers.value = Array.isArray(provRes?.providers) ? provRes.providers : [];
                channelBindings.value = Array.isArray(provRes?.bindings) ? provRes.bindings : [];
                knowledgeBases.value = Array.isArray(kbRes) ? kbRes : (kbRes?.items || []);
                if (!applyKbId.value && knowledgeBases.value.length > 0) {
                    applyKbId.value = knowledgeBases.value[0].id || knowledgeBases.value[0].Id;
                }
                if (!corpusKbId.value && knowledgeBases.value.length > 0) {
                    corpusKbId.value = knowledgeBases.value[0].id || knowledgeBases.value[0].Id;
                }
                if (!selectedGroupId.value && groups.value.length > 0) {
                    selectedGroupId.value = groups.value[0].id;
                }
                if (selectedGroupId.value) {
                    await loadRules(selectedGroupId.value);
                }
            } catch (e) {
                message.error('加载治理配置失败: ' + (e?.message || e));
            } finally {
                loading.value = false;
            }
        }

        async function loadRules(gid) {
            if (!gid) {
                rules.value = [];
                return;
            }
            checkedRuleIds.value = [];
            const res = unwrap(await nerCurationApi.getRules(gid));
            rules.value = Array.isArray(res) ? res : [];
        }

        async function selectGroup(gid) {
            selectedGroupId.value = gid;
            await loadRules(gid);
        }

        function openGroupModal(g = null) {
            if (g) {
                groupForm.id = g.id;
                groupForm.name = g.name;
                groupForm.description = g.description || '';
                groupForm.priority = g.priority ?? 100;
                groupForm.isEnabled = g.isEnabled !== false;
                groupForm.channels = [...(g.channels || ['fts', 'graph', 'reader', 'query'])];
                groupForm.targetProviders = [...(g.targetProviders || [])];
            } else {
                groupForm.id = '';
                groupForm.name = '';
                groupForm.description = '';
                groupForm.priority = 100;
                groupForm.isEnabled = true;
                groupForm.channels = ['fts', 'graph', 'reader', 'query'];
                groupForm.targetProviders = [];
            }
            showGroupModal.value = true;
        }

        async function saveGroup() {
            if (!groupForm.name.trim()) {
                message.warning('请输入规则组名称');
                return;
            }
            try {
                const saved = unwrap(await nerCurationApi.upsertGroup({
                    id: groupForm.id || null,
                    name: groupForm.name.trim(),
                    description: groupForm.description,
                    priority: groupForm.priority,
                    isEnabled: groupForm.isEnabled,
                    channels: groupForm.channels,
                    targetProviders: groupForm.targetProviders
                }));
                message.success('规则组已保存');
                showGroupModal.value = false;
                await loadAll();
                if (saved?.id) await selectGroup(saved.id);
            } catch (e) {
                message.error('保存失败: ' + (e?.message || e));
            }
        }

        async function removeGroup(id) {
            try {
                await nerCurationApi.deleteGroup(id);
                message.success('已删除规则组');
                if (selectedGroupId.value === id) selectedGroupId.value = '';
                await loadAll();
            } catch (e) {
                message.error('删除失败: ' + (e?.message || e));
            }
        }

        function openRuleModal() {
            ruleForm.ruleType = 'stopword';
            ruleForm.patternText = '';
            ruleForm.target = '';
            ruleForm.entityType = 'term';
            ruleForm.priority = 100;
            ruleForm.isEnabled = true;
            showRuleModal.value = true;
        }

        async function saveRulesBatch() {
            if (!selectedGroupId.value) return;
            const lines = ruleForm.patternText.split(/\r?\n/).map(s => s.trim()).filter(Boolean);
            if (lines.length === 0) {
                message.warning('请至少输入一条规则匹配词');
                return;
            }
            const payload = lines.map(line => {
                let pattern = line;
                let target = ruleForm.target || null;
                if (line.includes('=>')) {
                    const [l, r] = line.split('=>');
                    pattern = l.trim();
                    target = (r || '').trim();
                } else if (ruleForm.ruleType === 'no_merge' && line.includes('|')) {
                    const [l, r] = line.split('|');
                    pattern = l.trim();
                    target = (r || '').trim();
                }
                return {
                    groupId: selectedGroupId.value,
                    ruleType: ruleForm.ruleType,
                    pattern,
                    target,
                    entityType: (ruleForm.ruleType === 'whitelist' || ruleForm.ruleType === 'type_fix') ? ruleForm.entityType : null,
                    priority: ruleForm.priority,
                    isEnabled: ruleForm.isEnabled
                };
            });
            try {
                const res = unwrap(await nerCurationApi.upsertRulesBatch(payload));
                message.success(`已批量写入 ${res?.upserted ?? payload.length} 条规则`);
                showRuleModal.value = false;
                await loadAll();
            } catch (e) {
                message.error('写入规则失败: ' + (e?.message || e));
            }
        }

        async function deleteSelectedRules() {
            if (checkedRuleIds.value.length === 0) return;
            try {
                const res = unwrap(await nerCurationApi.deleteRulesBatch(checkedRuleIds.value));
                message.success(`已删除 ${res?.deleted ?? 0} 条规则`);
                await loadAll();
            } catch (e) {
                message.error('批量删除失败: ' + (e?.message || e));
            }
        }

        async function moveSelectedRules() {
            if (checkedRuleIds.value.length === 0 || !moveTargetGroupId.value) {
                message.warning('请选择目标规则组');
                return;
            }
            try {
                const res = unwrap(await nerCurationApi.moveRulesGroup(checkedRuleIds.value, moveTargetGroupId.value));
                message.success(`已迁移 ${res?.moved ?? 0} 条规则`);
                await loadAll();
            } catch (e) {
                message.error('迁移失败: ' + (e?.message || e));
            }
        }

        function openBindingModal() {
            if (!selectedGroup.value) return;
            const bnds = selectedGroup.value.bindings || [];
            if (bnds.some(b => b.scopeType === 'document')) {
                bindingForm.scopeType = 'document';
                bindingForm.kbIds = [...new Set(bnds.map(b => b.kbId).filter(Boolean))];
                bindingForm.docText = bnds.map(b => b.documentId).filter(Boolean).join('\n');
            } else if (bnds.some(b => b.scopeType === 'kb')) {
                bindingForm.scopeType = 'kb';
                bindingForm.kbIds = bnds.map(b => b.kbId).filter(Boolean);
                bindingForm.docText = '';
            } else {
                bindingForm.scopeType = 'global';
                bindingForm.kbIds = [];
                bindingForm.docText = '';
            }
            showBindingModal.value = true;
        }

        async function saveBindings() {
            if (!selectedGroupId.value) return;
            const list = [];
            if (bindingForm.scopeType === 'global') {
                list.push({ scopeType: 'global', kbId: null, documentId: null });
            } else if (bindingForm.scopeType === 'kb') {
                for (const kb of bindingForm.kbIds) {
                    list.push({ scopeType: 'kb', kbId: kb, documentId: null });
                }
            } else if (bindingForm.scopeType === 'document') {
                const docs = bindingForm.docText.split(/\r?\n/).map(s => s.trim()).filter(Boolean);
                const kb = bindingForm.kbIds[0] || null;
                for (const doc of docs) {
                    list.push({ scopeType: 'document', kbId: kb, documentId: doc });
                }
            }
            try {
                await nerCurationApi.replaceBindings(selectedGroupId.value, list);
                message.success('作用域绑定已更新');
                showBindingModal.value = false;
                await loadAll();
            } catch (e) {
                message.error('更新绑定失败: ' + (e?.message || e));
            }
        }

        async function runCompilePreview() {
            compileLoading.value = true;
            showCompileModal.value = true;
            try {
                compileResult.value = unwrap(await nerCurationApi.compilePreview({
                    channel: compileParams.channel,
                    kbId: compileParams.kbId || null,
                    documentId: compileParams.documentId || null,
                    providerId: compileParams.providerId
                }));
            } catch (e) {
                message.error('编译预览失败: ' + (e?.message || e));
            } finally {
                compileLoading.value = false;
            }
        }

        async function applyToKb() {
            if (!applyKbId.value) {
                message.warning('请选择知识库');
                return;
            }
            applying.value = true;
            try {
                const res = unwrap(await nerCurationApi.applyInPlace(applyKbId.value));
                message.success(`已就地应用到知识库 ${res.kbId}，影响 ${res.affected} 条节点/边记录`);
            } catch (e) {
                message.error('应用失败: ' + (e?.message || e));
            } finally {
                applying.value = false;
            }
        }

        function resetChannelProviderForm() {
            cpForm.id = null;
            cpForm.channel = 'graph';
            cpForm.kbId = null;
            cpForm.providerId = 'jieba';
            cpForm.fallbackProviderId = 'jieba';
            cpForm.isEnabled = true;
        }

        function editChannelProvider(row) {
            if (!row) return;
            cpForm.id = row.id;
            cpForm.channel = row.channel;
            cpForm.kbId = row.kbId || null;
            cpForm.providerId = row.providerId;
            cpForm.fallbackProviderId = row.fallbackProviderId || 'jieba';
            cpForm.isEnabled = Boolean(row.isEnabled);
        }

        async function saveChannelProvider() {
            try {
                await nerCurationApi.upsertChannelProvider({
                    id: cpForm.id || null,
                    channel: cpForm.channel,
                    kbId: cpForm.kbId || null,
                    providerId: cpForm.providerId,
                    fallbackProviderId: cpForm.fallbackProviderId,
                    isEnabled: cpForm.isEnabled
                });
                message.success(cpForm.id ? '渠道后端路由已更新' : '渠道后端路由已新增');
                resetChannelProviderForm();
                await loadAll();
            } catch (e) {
                message.error('保存路由失败: ' + (e?.response?.data?.error || e?.message || e));
            }
        }

        async function toggleChannelProviderEnabled(row, enabled) {
            if (!row) return;
            try {
                await nerCurationApi.upsertChannelProvider({
                    id: row.id,
                    channel: row.channel,
                    kbId: row.kbId || null,
                    providerId: row.providerId,
                    fallbackProviderId: row.fallbackProviderId || 'jieba',
                    configJson: row.configJson || '{}',
                    isEnabled: Boolean(enabled)
                });
                row.isEnabled = Boolean(enabled);
                message.success(enabled ? '路由已启用' : '路由已停用');
            } catch (e) {
                message.error('切换状态失败: ' + (e?.response?.data?.error || e?.message || e));
                await loadAll();
            }
        }

        async function deleteChannelProvider(row) {
            if (!row?.id) return;
            try {
                await nerCurationApi.deleteChannelProvider(row.id);
                message.success('已删除路由绑定');
                if (cpForm.id === row.id) resetChannelProviderForm();
                await loadAll();
            } catch (e) {
                message.error('删除路由失败: ' + (e?.response?.data?.error || e?.message || e));
            }
        }

        async function warmupProvider(providerId) {
            if (!providerId) return;
            warmingProviderId.value = providerId;
            try {
                const res = unwrap(await nerCurationApi.warmupProvider(providerId));
                if (res?.success) {
                    message.success(`提供者 ${providerId} 预热完成 (Ready)`);
                } else {
                    message.warning(`提供者 ${providerId} 状态: ${res?.state || '未就绪'}${res?.lastError ? ' - ' + res.lastError : ''}`);
                }
                await loadAll();
            } catch (e) {
                message.error('预热失败: ' + (e?.response?.data?.error || e?.message || e));
            } finally {
                warmingProviderId.value = '';
            }
        }

        const kbLabelMap = computed(() => {
            const map = new Map();
            for (const kb of (kbOptions.value || [])) {
                if (kb?.value) map.set(kb.value, kb.label);
            }
            return map;
        });

        const channelBindingColumns = [
            { title: '渠道', key: 'channel', width: 90 },
            {
                title: '知识库作用域',
                key: 'kbId',
                minWidth: 160,
                render: r => r.kbId
                    ? h(NTag, { size: 'small', type: 'info', bordered: false }, { default: () => kbLabelMap.value.get(r.kbId) || r.kbId })
                    : h(NTag, { size: 'small', bordered: false }, { default: () => '全局 (*)' })
            },
            { title: '主后端', key: 'providerId', width: 100 },
            { title: '熔断降级', key: 'fallbackProviderId', width: 100 },
            {
                title: '启用',
                key: 'isEnabled',
                width: 80,
                render: r => h(NSwitch, {
                    size: 'small',
                    value: Boolean(r.isEnabled),
                    'onUpdate:value': (val) => toggleChannelProviderEnabled(r, val)
                })
            },
            {
                title: '操作',
                key: 'actions',
                width: 150,
                render: r => h(NSpace, { size: 6, wrap: false }, {
                    default: () => [
                        h(NButton, {
                            size: 'tiny',
                            secondary: true,
                            type: cpForm.id === r.id ? 'primary' : 'default',
                            onClick: () => editChannelProvider(r)
                        }, { default: () => '编辑' }),
                        r.kbId
                            ? h(NPopconfirm, {
                                onPositiveClick: () => deleteChannelProvider(r)
                            }, {
                                trigger: () => h(NButton, { size: 'tiny', type: 'error', secondary: true }, { default: () => '删除' }),
                                default: () => `确认删除 ${r.channel} 的该知识库路由绑定吗？`
                            })
                            : h(NButton, {
                                size: 'tiny',
                                disabled: true,
                                title: '全局默认路由不可删除，请直接点击「编辑」修改'
                            }, { default: () => '默认' })
                    ]
                })
            }
        ];

        async function runPlayground() {
            pgLoading.value = true;
            try {
                pgResult.value = unwrap(await nerCurationApi.playground({
                    text: pgForm.text,
                    channel: pgForm.channel,
                    kbId: pgForm.kbId || null,
                    providerIds: pgForm.providerIds
                }));
            } catch (e) {
                message.error('Playground 运行失败: ' + (e?.message || e));
            } finally {
                pgLoading.value = false;
            }
        }

        function applyPreset(target, presetId) {
            const p = presets.value.find(x => x.id === presetId);
            if (!p) return;
            if (target === 'pg') {
                pgPresetId.value = presetId;
                pgForm.text = p.text;
            } else {
                bmPresetId.value = presetId;
                bmForm.text = p.text;
                bmForm.groundTruthText = (p.groundTruth || []).join('\n');
            }
            message.info(`已加载预设语料: ${p.name}（${p.charCount} 字）`);
        }

        async function loadKbCorpusInto(target) {
            const kbId = corpusKbId.value || applyKbId.value;
            if (!kbId) {
                message.warning('请先选择一个知识库');
                return;
            }
            loadingCorpus.value = true;
            try {
                const maxChars = target === 'pg' ? 28000 : 100000;
                const res = unwrap(await nerCurationApi.loadKbCorpus({ kbId, maxChars }));
                if (target === 'pg') {
                    pgForm.text = res.text || '';
                    pgForm.kbId = kbId;
                } else {
                    bmForm.text = res.text || '';
                    bmForm.kbId = kbId;
                    bmForm.groundTruthText = '';
                }
                message.success(`已加载知识库文档《${res.title || res.documentId}》（${res.charCount} 字）`);
            } catch (e) {
                message.error('加载知识库文档失败: ' + (e?.response?.data?.error || e?.message || e));
            } finally {
                loadingCorpus.value = false;
            }
        }

        async function quickCurateTerm(rawTerm, ruleType) {
            const term = (rawTerm || '').split('|')[0].trim();
            if (!term) return;
            const gid = selectedGroupId.value || groups.value[0]?.id;
            if (!gid) {
                message.warning('请先创建一个规则组');
                return;
            }
            try {
                await nerCurationApi.upsertRulesBatch([{
                    groupId: gid,
                    ruleType,
                    pattern: term,
                    entityType: ruleType === 'whitelist' ? 'term' : null,
                    priority: 200,
                    isEnabled: true
                }]);
                message.success(`已将「${term}」加入${ruleType === 'stopword' ? '停用词' : '白名单'}`);
                await loadAll();
            } catch (e) {
                message.error('写入规则失败: ' + (e?.message || e));
            }
        }

        function parseGroundTruthInput(rawText) {
            const lines = (rawText || '').split(/[\r\n]+/).map(s => s.trim()).filter(Boolean);
            const result = [];
            for (const line of lines) {
                if (line.includes('|')) {
                    result.push(line);
                    continue;
                }
                const parts = line.split(/[,，]+/).map(s => s.trim()).filter(Boolean);
                if (parts.length === 2 && /^(person|location|org|term|product|event|time|misc)$/i.test(parts[1])) {
                    result.push(`${parts[0]}|${parts[1].toLowerCase()}`);
                } else {
                    result.push(...parts);
                }
            }
            return result;
        }

        async function runBenchmark() {
            bmLoading.value = true;
            try {
                const gt = parseGroundTruthInput(bmForm.groundTruthText);
                bmResult.value = unwrap(await nerCurationApi.benchmark({
                    text: bmForm.text,
                    channel: bmForm.channel,
                    kbId: bmForm.kbId || null,
                    providerIds: bmForm.providerIds,
                    groundTruth: gt
                }));
            } catch (e) {
                message.error('Benchmark 运行失败: ' + (e?.message || e));
            } finally {
                bmLoading.value = false;
            }
        }

        const ruleColumns = [
            { type: 'selection' },
            { title: '类型', key: 'ruleType', width: 95 },
            { title: '匹配词 / Pattern', key: 'pattern', minWidth: 110, ellipsis: { tooltip: true } },
            { title: '目标 / 标准名', key: 'canonicalName', minWidth: 100, ellipsis: { tooltip: true }, render: r => r.canonicalName || '-' },
            { title: '实体类别', key: 'entityType', width: 85, render: r => r.entityType || '-' },
            { title: '优先级', key: 'salience', width: 70 },
            { title: '状态', key: 'status', width: 80 }
        ];

        const benchmarkColumns = [
            { title: '后端 Provider', key: 'displayName', minWidth: 140, ellipsis: { tooltip: true } },
            { title: '状态', key: 'state', width: 105, render: r => (r.degraded || r.state === 'Degraded') ? h(NTag, { size: 'tiny', type: 'warning', title: r.degradedReason || '熔断降级至 Jieba' }, () => '降级(Jieba)') : r.state },
            { title: '分片', key: 'windowCount', width: 55 },
            { title: '耗时(ms)', key: 'elapsedMs', width: 75 },
            { title: '吞吐(字/s)', key: 'charsPerSec', width: 85 },
            { title: '实体', key: 'uniqueEntities', width: 55 },
            { title: 'Exact F1', key: 'f1', width: 88, render: r => r.f1 != null ? (r.f1 * 100).toFixed(1) + '%' : (r.recallVsBaseline != null ? (r.recallVsBaseline * 100).toFixed(1) + (r.sampledForLlm ? '% (20K采样)' : '% (基线)') : '-') },
            { title: 'Strict F1', key: 'strictF1', width: 78, render: r => r.strictF1 != null ? (r.strictF1 * 100).toFixed(1) + '%' : '-' },
            { title: 'Precision', key: 'precision', width: 78, render: r => r.precision != null ? (r.precision * 100).toFixed(1) + '%' : '-' },
            { title: 'Recall', key: 'recall', width: 70, render: r => r.recall != null ? (r.recall * 100).toFixed(1) + '%' : '-' }
        ];

        onMounted(loadAll);

        return {
            activeTab, loading, groups, selectedGroupId, selectedGroup, rules, checkedRuleIds,
            knowledgeBases, kbOptions, providers, providerOptions, channelBindings,
            showGroupModal, groupForm, showRuleModal, ruleForm, showBindingModal, bindingForm,
            moveTargetGroupId, applyKbId, applying, showCompileModal, compileLoading, compileResult, compileParams,
            cpForm, presets, presetOptions, pgPresetId, bmPresetId, pgEntityFilter, corpusKbId, loadingCorpus, applyPreset, loadKbCorpusInto, quickCurateTerm, pgForm, pgLoading, pgResult, bmForm, bmLoading, bmResult,
            RULE_TYPE_OPTIONS, CHANNEL_OPTIONS, ENTITY_TYPE_OPTIONS, STATUS_TAG_TYPE,
            ruleColumns, benchmarkColumns,
            selectGroup, openGroupModal, saveGroup, removeGroup, openRuleModal, saveRulesBatch,
            deleteSelectedRules, moveSelectedRules, openBindingModal, saveBindings,
            runCompilePreview, applyToKb, saveChannelProvider, editChannelProvider, resetChannelProviderForm,
            deleteChannelProvider, toggleChannelProviderEnabled, channelBindingColumns,
            warmingProviderId, warmupProvider, runPlayground, runBenchmark
        };
    },
    template: `
    <div style="padding: 16px; max-width: 1440px; margin: 0 auto; overflow-x: hidden;">
        <n-card size="small" style="margin-bottom: 16px;">
            <template #header>
                <div style="display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px;">
                    <span style="font-weight: 600;">词法分词与 NER 统一治理中心</span>
                    <n-space align="center" wrap :size="8">
                        <n-select v-model:value="applyKbId" :options="kbOptions" placeholder="选择知识库" style="width: 200px; max-width: 100%;" size="small" />
                        <n-button type="primary" size="small" :loading="applying" @click="applyToKb">立即应用到知识库图谱</n-button>
                        <n-button size="small" @click="runCompilePreview">冲突与编译诊断</n-button>
                    </n-space>
                </div>
            </template>
            <n-text depth="3">
                统一管理停用词屏蔽、专名白名单、别名归并、类型修正、不可拆词与不可合并规则，联动 FTS5 索引、知识图谱、文档阅读器与查询扩展四渠道。
            </n-text>
        </n-card>

        <n-tabs v-model:value="activeTab" type="line" animated>
            <n-tab-pane name="rules" tab="规则组与多维治理">
                <div style="display: flex; flex-wrap: wrap; gap: 16px; align-items: flex-start;">
                    <n-card title="治理规则组" size="small" style="flex: 1 1 260px; min-width: 0; max-width: 100%;">
                        <template #header-extra>
                            <n-button type="primary" size="tiny" @click="openGroupModal(null)">+ 新建组</n-button>
                        </template>
                        <n-spin :show="loading">
                            <n-space vertical size="small">
                                <div v-for="g in groups" :key="g.id"
                                    @click="selectGroup(g.id)"
                                    :style="{
                                        padding: '10px 12px',
                                        borderRadius: '8px',
                                        cursor: 'pointer',
                                        border: selectedGroupId === g.id ? '1px solid #18a058' : '1px solid rgba(128,128,128,0.2)',
                                        background: selectedGroupId === g.id ? 'rgba(24,160,88,0.08)' : 'transparent'
                                    }">
                                    <div style="display:flex; justify-content:space-between; align-items:flex-start; gap:8px;">
                                        <strong style="word-break: break-word; min-width: 0;">{{ g.name }}</strong>
                                        <n-tag size="tiny" :type="g.isEnabled ? 'success' : 'default'" style="flex-shrink: 0;">P{{ g.priority }}</n-tag>
                                    </div>
                                    <div style="margin-top:6px; display:flex; flex-wrap:wrap; gap:4px;">
                                        <n-tag v-for="ch in (g.channels || [])" :key="ch" size="tiny" :bordered="false">{{ ch }}</n-tag>
                                        <n-tag size="tiny" type="info">{{ g.ruleCount || 0 }} 条</n-tag>
                                    </div>
                                    <div style="margin-top:6px; display:flex; gap:8px;">
                                        <n-button size="tiny" quaternary @click.stop="openGroupModal(g)">编辑</n-button>
                                        <n-popconfirm @positive-click="removeGroup(g.id)">
                                            <template #trigger>
                                                <n-button size="tiny" quaternary type="error" @click.stop>删除</n-button>
                                            </template>
                                            确认删除此规则组及其全部规则？
                                        </n-popconfirm>
                                    </div>
                                </div>
                            </n-space>
                        </n-spin>
                    </n-card>

                    <n-card size="small" style="flex: 999 1 540px; min-width: 0; max-width: 100%;">
                        <template #header>
                            <div style="display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px;">
                                <span style="font-weight: 600; word-break: break-word;">{{ selectedGroup ? ('规则明细 — ' + selectedGroup.name) : '规则明细' }}</span>
                                <n-space v-if="selectedGroup" wrap :size="8">
                                    <n-button size="small" @click="openBindingModal">作用域绑定 ({{ (selectedGroup.bindings || []).length }})</n-button>
                                    <n-button type="primary" size="small" @click="openRuleModal">+ 批量录入规则</n-button>
                                </n-space>
                            </div>
                        </template>

                        <n-space v-if="checkedRuleIds.length > 0" style="margin-bottom: 12px;" align="center" wrap>
                            <n-tag type="info">已选 {{ checkedRuleIds.length }} 项</n-tag>
                            <n-select v-model:value="moveTargetGroupId" :options="groups.map(x => ({ label: x.name, value: x.id }))" placeholder="迁移到规则组" size="small" style="width: 180px" />
                            <n-button size="small" @click="moveSelectedRules">批量迁移</n-button>
                            <n-popconfirm @positive-click="deleteSelectedRules">
                                <template #trigger>
                                    <n-button size="small" type="error">批量删除</n-button>
                                </template>
                                确认删除选中的 {{ checkedRuleIds.length }} 条规则？
                            </n-popconfirm>
                        </n-space>

                        <n-data-table
                            v-if="selectedGroup"
                            :columns="ruleColumns"
                            :data="rules"
                            :row-key="r => r.id"
                            v-model:checked-row-keys="checkedRuleIds"
                            :pagination="{ pageSize: 12 }"
                            :scroll-x="620"
                            size="small"
                        />
                        <n-empty v-else description="请在左侧选择一个规则组" />
                    </n-card>
                </div>
            </n-tab-pane>

            <n-tab-pane name="providers" tab="渠道-后端路由矩阵">
                <n-space vertical size="large">
                    <n-card title="已注册 NER 后端提供者 (Provider Adapters)" size="small">
                        <div style="display: grid; grid-template-columns: repeat(auto-fill, minmax(260px, 1fr)); gap: 12px;">
                            <n-card v-for="p in providers" :key="p.providerId" size="small" embedded>
                                <div style="display:flex; justify-content:space-between; align-items:center;">
                                    <strong>{{ p.displayName }}</strong>
                                    <n-tag size="small" :type="p.state === 'Ready' ? 'success' : (p.state === 'Uninitialized' ? 'info' : (p.state === 'Unavailable' ? 'warning' : 'error'))">
                                        {{ p.state === 'Uninitialized' ? '待预热 (懒加载)' : p.state }}
                                    </n-tag>
                                </div>
                                <div style="margin-top:6px; font-size:12px; opacity:0.75;">
                                    ID: {{ p.providerId }} | 分片上限: {{ p.capabilities?.maxCharsPerChunk }} 字
                                </div>
                                <div v-if="p.lastError" style="margin-top:6px; font-size:12px; color:#d03050;">
                                    {{ p.lastError }}
                                </div>
                                <div v-if="p.state === 'Uninitialized'" style="margin-top:8px;">
                                    <n-button size="tiny" secondary type="info" :loading="warmingProviderId === p.providerId" @click="warmupProvider(p.providerId)">
                                        预热加载
                                    </n-button>
                                </div>
                                <div v-if="p.state === 'Unavailable'" style="margin-top:8px;">
                                    <n-button v-if="p.providerId === 'onnx'" size="tiny" secondary type="primary" @click="$router.push('/models?tab=ocr')">前往模型管理配置 →</n-button>
                                    <n-button v-else-if="p.providerId === 'http'" size="tiny" secondary type="primary" @click="$router.push('/settings?tab=network')">前往系统设置配置 →</n-button>
                                    <n-button v-else-if="p.providerId === 'llm'" size="tiny" secondary type="primary" @click="$router.push('/models?tab=chat')">前往模型管理启用 →</n-button>
                                </div>
                            </n-card>
                        </div>
                    </n-card>

                    <n-card title="配置渠道路由绑定" size="small">
                        <template #header-extra>
                            <n-tag v-if="cpForm.id" size="small" type="info" :bordered="false">
                                正在编辑: {{ cpForm.id }}
                            </n-tag>
                        </template>
                        <n-space align="center" wrap style="margin-bottom: 12px;">
                            <n-select v-model:value="cpForm.channel" :options="CHANNEL_OPTIONS" style="width: 180px" size="small" />
                            <n-select v-model:value="cpForm.kbId" :options="kbOptions" clearable placeholder="全局默认 (或选定 KB)" style="width: 220px" size="small" />
                            <n-select v-model:value="cpForm.providerId" :options="providerOptions" style="width: 220px" size="small" />
                            <n-select v-model:value="cpForm.fallbackProviderId" :options="providerOptions" placeholder="熔断降级后端" style="width: 180px" size="small" />
                            <n-switch v-model:value="cpForm.isEnabled" />
                            <n-button type="primary" size="small" @click="saveChannelProvider">{{ cpForm.id ? '更新路由' : '新增路由' }}</n-button>
                            <n-button v-if="cpForm.id" size="small" secondary @click="resetChannelProviderForm">取消编辑</n-button>
                        </n-space>
                        <n-data-table
                            size="small"
                            :scroll-x="680"
                            :data="channelBindings"
                            :columns="channelBindingColumns"
                        />
                    </n-card>
                </n-space>
            </n-tab-pane>

            <n-tab-pane name="playground" tab="Playground 与 Benchmark">
                <n-space vertical size="large">
                    <n-card title="多后端实时抽取对比 Playground（30,000 字长文本滑窗支持）" size="small">
                        <n-space vertical>
                            <n-space align="center" wrap>
                                <n-select v-model:value="pgPresetId" :options="presetOptions" placeholder="选择多领域预设语料（含万字长文本）" style="width: min(75vw, 310px)" size="small" @update:value="v => applyPreset('pg', v)" />
                                <n-select v-model:value="corpusKbId" :options="kbOptions" placeholder="选择知识库" style="width: 190px" size="small" />
                                <n-button size="small" secondary :loading="loadingCorpus" @click="loadKbCorpusInto('pg')">加载知识库真实文档</n-button>
                                <n-tag size="small" type="info">当前 {{ (pgForm.text || '').length }} 字</n-tag>
                            </n-space>
                            <n-input v-model:value="pgForm.text" type="textarea" :rows="4" placeholder="输入测试文本（支持最长 30,000 字滑窗测试）..." />
                            <n-space align="center" wrap>
                                <n-select v-model:value="pgForm.channel" :options="CHANNEL_OPTIONS" style="width: 160px" size="small" />
                                <n-select v-model:value="pgForm.kbId" :options="kbOptions" clearable placeholder="全局规则" style="width: 200px" size="small" />
                                <n-checkbox-group v-model:value="pgForm.providerIds">
                                    <n-space>
                                        <n-checkbox v-for="p in providers" :key="p.providerId" :value="p.providerId" :label="p.providerId" />
                                    </n-space>
                                </n-checkbox-group>
                                <n-button type="primary" size="small" :loading="pgLoading" @click="runPlayground">运行对比</n-button>
                            </n-space>

                            <n-input v-if="pgResult" v-model:value="pgEntityFilter" placeholder="过滤高亮实体名称（长文本结果按频次聚合 Top-120）..." clearable size="small" style="max-width: 340px;" />

                            <div v-if="pgResult" style="display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 12px; margin-top: 8px;">
                                <n-card v-for="r in pgResult.results" :key="r.providerId" size="small" :title="r.displayName">
                                    <template #header-extra>
                                        <n-space :size="4" align="center">
                                            <n-tag v-if="r.degraded || r.state === 'Degraded'" size="tiny" type="warning" :title="r.degradedReason || '熔断降级至 Jieba'">熔断降级(Jieba)</n-tag>
                                            <n-tag size="tiny" type="info">{{ r.elapsedMs.toFixed(1) }} ms | {{ r.windowCount || 1 }} 窗 | {{ r.uniqueCount ?? r.entityCount }}/{{ r.entityCount }} 实体</n-tag>
                                        </n-space>
                                    </template>
                                    <n-alert v-if="r.error || r.degradedReason" type="warning" size="small" style="margin-bottom:8px;">{{ r.error || ('已熔断降级至 Jieba：' + r.degradedReason) }}</n-alert>
                                    <div style="display:flex; flex-wrap:wrap; gap:6px; max-height: 220px; overflow-y: auto;">
                                        <n-tag v-for="(sp, idx) in (r.aggregatedEntities || r.spans || []).filter(x => !pgEntityFilter || x.name.toLowerCase().includes(pgEntityFilter.toLowerCase()))" :key="idx" size="small" :type="sp.type === 'person' ? 'success' : (sp.type === 'location' ? 'info' : 'warning')">
                                            {{ sp.name }} ({{ sp.type }})<template v-if="sp.count > 1"> ×{{ sp.count }}</template>
                                        </n-tag>
                                    </div>
                                </n-card>
                            </div>
                        </n-space>
                    </n-card>

                    <n-card title="性能与准确度 Benchmark 基准评测（200,000 字长文本压测 · 四维指标）" size="small">
                        <n-space vertical>
                            <n-space align="center" wrap>
                                <n-select v-model:value="bmPresetId" :options="presetOptions" placeholder="选择多领域预设语料（含万字压测集）" style="width: min(75vw, 310px)" size="small" @update:value="v => applyPreset('bm', v)" />
                                <n-select v-model:value="corpusKbId" :options="kbOptions" placeholder="选择知识库" style="width: 190px" size="small" />
                                <n-button size="small" secondary :loading="loadingCorpus" @click="loadKbCorpusInto('bm')">加载知识库真实文档</n-button>
                                <n-tag size="small" type="info">当前 {{ (bmForm.text || '').length }} 字</n-tag>
                            </n-space>
                            <n-input v-model:value="bmForm.text" type="textarea" :rows="3" placeholder="输入基准语料（支持最长 200,000 字；LLM/Cascade 超过 20K 字时自动采样前 20K 字防超时）..." />
                            <n-input v-model:value="bmForm.groundTruthText" type="textarea" :rows="2" placeholder="可选 Ground Truth（支持纯实体名或 '实体名|类型' 如 张三丰|person 计算 Strict F1；留空则计算 Recall vs jieba 基线）" />
                            <n-space align="center" wrap>
                                <n-select v-model:value="bmForm.channel" :options="CHANNEL_OPTIONS" style="width: 160px" size="small" />
                                <n-checkbox-group v-model:value="bmForm.providerIds">
                                    <n-space>
                                        <n-checkbox v-for="p in providers" :key="p.providerId" :value="p.providerId" :label="p.providerId" />
                                    </n-space>
                                </n-checkbox-group>
                                <n-button type="primary" size="small" :loading="bmLoading" @click="runBenchmark">运行 Benchmark</n-button>
                            </n-space>
                            <n-data-table v-if="bmResult" :columns="benchmarkColumns" :data="bmResult.metrics" :scroll-x="820" style="width: 100%;" size="small" />
                            <div v-if="bmResult && bmResult.hasGroundTruth" style="display: grid; grid-template-columns: repeat(auto-fit, minmax(280px, 1fr)); gap: 12px;">
                                <n-card v-for="m in bmResult.metrics" :key="m.providerId" size="small" :title="m.displayName + ' — 误差诊断'" embedded>
                                    <div v-if="m.sampledForLlm" style="font-size:12px; color:#f0a020; margin-bottom:6px;">已自动采样前 {{ m.evaluatedChars }} 字运行 LLM 评测</div>
                                    <div style="margin-bottom: 6px; font-size: 12px;">
                                        <strong>漏召 Missed ({{ (m.missed || []).length }})：</strong>
                                        <n-space :size="4" wrap style="margin-top:4px;">
                                            <n-tag v-for="item in (m.missed || []).slice(0, 12)" :key="item" size="tiny" type="error" style="cursor:pointer" @click="quickCurateTerm(item, 'whitelist')" title="点击一键加入白名单">
                                                {{ item }} (+白名单)
                                            </n-tag>
                                            <span v-if="!(m.missed || []).length" style="opacity:0.6">无漏召</span>
                                        </n-space>
                                    </div>
                                    <div style="font-size: 12px;">
                                        <strong>误召 Spurious ({{ (m.spurious || []).length }})：</strong>
                                        <n-space :size="4" wrap style="margin-top:4px;">
                                            <n-tag v-for="item in (m.spurious || []).slice(0, 12)" :key="item" size="tiny" type="warning" style="cursor:pointer" @click="quickCurateTerm(item, 'stopword')" title="点击一键加入停用词">
                                                {{ item }} (+停用词)
                                            </n-tag>
                                            <span v-if="!(m.spurious || []).length" style="opacity:0.6">无多余误召</span>
                                        </n-space>
                                    </div>
                                </n-card>
                            </div>
                        </n-space>
                    </n-card>
                </n-space>
            </n-tab-pane>
        </n-tabs>

        <!-- 规则组编辑弹窗 -->
        <n-modal v-model:show="showGroupModal" preset="card" title="规则组设置" style="width: min(92vw, 520px);">
            <n-form label-placement="left" label-width="95">
                <n-form-item label="名称"><n-input v-model:value="groupForm.name" /></n-form-item>
                <n-form-item label="说明"><n-input v-model:value="groupForm.description" /></n-form-item>
                <n-form-item label="优先级"><n-input-number v-model:value="groupForm.priority" :min="0" :max="1000" /></n-form-item>
                <n-form-item label="生效渠道">
                    <n-checkbox-group v-model:value="groupForm.channels">
                        <n-space><n-checkbox v-for="c in CHANNEL_OPTIONS" :key="c.value" :value="c.value" :label="c.label" /></n-space>
                    </n-checkbox-group>
                </n-form-item>
                <n-form-item label="启用"><n-switch v-model:value="groupForm.isEnabled" /></n-form-item>
            </n-form>
            <template #footer>
                <n-space justify="end">
                    <n-button @click="showGroupModal = false">取消</n-button>
                    <n-button type="primary" @click="saveGroup">保存</n-button>
                </n-space>
            </template>
        </n-modal>

        <!-- 批量录入规则弹窗 -->
        <n-modal v-model:show="showRuleModal" preset="card" title="批量录入治理规则" style="width: min(92vw, 560px);">
            <n-form label-placement="left" label-width="100">
                <n-form-item label="规则类型"><n-select v-model:value="ruleForm.ruleType" :options="RULE_TYPE_OPTIONS" /></n-form-item>
                <n-form-item label="批量规则">
                    <n-input v-model:value="ruleForm.patternText" type="textarea" :rows="6" placeholder="每行一条。别名/强制拆词支持 '别名=>标准名' 或 '组合词=>词1 词2'；不可合并支持 '词A|词B'" />
                </n-form-item>
                <n-form-item v-if="ruleForm.ruleType === 'whitelist' || ruleForm.ruleType === 'type_fix'" label="实体类型">
                    <n-select v-model:value="ruleForm.entityType" :options="ENTITY_TYPE_OPTIONS" />
                </n-form-item>
                <n-form-item label="优先级"><n-input-number v-model:value="ruleForm.priority" :min="0" :max="1000" /></n-form-item>
            </n-form>
            <template #footer>
                <n-space justify="end">
                    <n-button @click="showRuleModal = false">取消</n-button>
                    <n-button type="primary" @click="saveRulesBatch">批量写入</n-button>
                </n-space>
            </template>
        </n-modal>

        <!-- 作用域绑定弹窗 -->
        <n-modal v-model:show="showBindingModal" preset="card" title="多维作用域绑定" style="width: min(92vw, 520px);">
            <n-form label-placement="left" label-width="95">
                <n-form-item label="绑定粒度">
                    <n-select v-model:value="bindingForm.scopeType" :options="[
                        { label: '全局 (Global)', value: 'global' },
                        { label: '多知识库 (KB)', value: 'kb' },
                        { label: '文档级 (Document)', value: 'document' }
                    ]" />
                </n-form-item>
                <n-form-item v-if="bindingForm.scopeType !== 'global'" label="目标知识库">
                    <n-select v-model:value="bindingForm.kbIds" multiple :options="kbOptions" />
                </n-form-item>
                <n-form-item v-if="bindingForm.scopeType === 'document'" label="文档路径/ID">
                    <n-input v-model:value="bindingForm.docText" type="textarea" :rows="4" placeholder="每行一个文档路径或 ID" />
                </n-form-item>
            </n-form>
            <template #footer>
                <n-space justify="end">
                    <n-button @click="showBindingModal = false">取消</n-button>
                    <n-button type="primary" @click="saveBindings">保存绑定</n-button>
                </n-space>
            </template>
        </n-modal>

        <!-- 编译冲突诊断弹窗 -->
        <n-modal v-model:show="showCompileModal" preset="card" title="规则编译与冲突裁决诊断" style="width: min(94vw, 720px);">
            <n-spin :show="compileLoading">
                <div v-if="compileResult">
                    <n-space style="margin-bottom: 12px;">
                        <n-tag type="info">渠道: {{ compileResult.channel }}</n-tag>
                        <n-tag type="success">停用词: {{ compileResult.counts?.stopwords }}</n-tag>
                        <n-tag type="success">白名单: {{ compileResult.counts?.whitelist }}</n-tag>
                        <n-tag type="warning">别名: {{ compileResult.counts?.aliases }}</n-tag>
                        <n-tag>不可拆: {{ compileResult.counts?.noSplits }}</n-tag>
                    </n-space>
                    <n-data-table
                        size="small"
                        :max-height="340"
                        :data="compileResult.diagnostics || []"
                        :columns="[
                            { title: '规则组', key: 'groupName', width: 130 },
                            { title: '类型', key: 'ruleType', width: 95 },
                            { title: 'Pattern', key: 'pattern', width: 120 },
                            { title: '作用域', key: 'scopeType', width: 85 },
                            { title: '状态', key: 'effectiveStatus', width: 110 },
                            { title: '说明', key: 'reason' }
                        ]"
                    />
                </div>
            </n-spin>
        </n-modal>
    </div>
    `
});

export default component;
