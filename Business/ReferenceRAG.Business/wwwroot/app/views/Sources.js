import { defineComponent as _defineComponent } from 'vue';
import { ref, computed, h, onMounted, onUnmounted, onActivated } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import { useMessage, useDialog, NButton, NSpace, NTag, NPopconfirm, NInput, NInputGroup, NRadioGroup, NRadio, NText, NAlert, NCard, NForm, NFormItem, NDataTable, NModal, NSelect, NDropdown } from 'naive-ui';
import { sourcesApi, knowledgeBasesApi } from '/app/api/index.js';
import { isDesktop, selectFolder } from '/core/platform.js';
import { JobCenter } from '/core/jobs/JobCenter.js';
import { useBreakpoints } from '/core/responsive.js';
import FolderPickerModal from '/app/components/FolderPickerModal.js';
import SourceFileManagerDrawer from '/app/components/SourceFileManagerDrawer.js';

const component = /*@__PURE__*/ _defineComponent({
    ...{ name: 'Sources' },
    components: { FolderPickerModal, SourceFileManagerDrawer },
    __name: 'Sources',
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const route = useRoute();
        const message = useMessage();
        const dialog = useDialog();
        const { isMobile } = useBreakpoints();
        const formRef = ref(null);
        const loading = ref(false);
        const creating = ref(false);
        const sources = ref([]);

        // 知识库挂载状态
        const knowledgeBases = ref([]);
        const linkModalVisible = ref(false);
        const linkTargets = ref([]);
        const linkKbId = ref(null);
        const linking = ref(false);
        const checkedRowKeys = ref([]);

        // 从知识库管理「在源管理中查看」反向跳转过来时，高亮对应源行
        const highlightedPath = ref('');
        const normalizePath = (p) => (p || '').replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
        const rowProps = (row) => {
            if (!highlightedPath.value) return {};
            return normalizePath(row.path) === normalizePath(highlightedPath.value)
                ? { style: 'background: rgba(24,160,88,0.14);' }
                : {};
        };
        const syncFromRoute = () => {
            highlightedPath.value = route.query?.path ? String(route.query.path) : '';
        };

        // P2 挂载漂移对账（首版只读报告；清理/重绑需逐项确认）
        const showReconcilePanel = ref(false);
        const reconcileReport = ref(null);
        const reconcileIssues = ref([]);
        const reconcileLoading = ref(false);
        const driftKindLabel = (kind) => ({ Orphaned: '孤儿', Unlinked: '未挂载', Drifted: '路径漂移' })[kind] || kind;
        const driftKindType = (kind) => ({ Orphaned: 'error', Unlinked: 'warning', Drifted: 'info' })[kind] || 'default';

        // 行级漂移标记：以最近一次对账报告为准，便于不打开面板也能发现异常行
        const driftByPath = ref({});
        const buildDriftMap = (issues) => {
            const map = {};
            for (const issue of issues || []) {
                if (!issue?.path) continue;
                map[issue.path] = { kind: issue.kind, label: driftKindLabel(issue.kind), type: driftKindType(issue.kind) };
            }
            return map;
        };
        const loadLatestDrift = async () => {
            try {
                const res = await knowledgeBasesApi.getLatestReconcile();
                if (!res || res.status === 204 || !res.data) {
                    driftByPath.value = {};
                    return;
                }
                reconcileReport.value = res.data;
                reconcileIssues.value = res.data.issues || [];
                driftByPath.value = buildDriftMap(reconcileIssues.value);
            } catch {
                driftByPath.value = {};
            }
        };

        const runReconcile = async () => {
            reconcileLoading.value = true;
            try {
                const res = await knowledgeBasesApi.reconcile();
                reconcileReport.value = res.data || null;
                reconcileIssues.value = res.data?.issues || [];
                driftByPath.value = buildDriftMap(reconcileIssues.value);
            } catch (err) {
                message.error('对账失败：' + (err.response?.data?.message || err.message));
            } finally {
                reconcileLoading.value = false;
            }
        };
        const openReconcilePanel = async () => {
            showReconcilePanel.value = true;
            await runReconcile();
        };
        const cleanupOrphanIssue = (issue) => {
            dialog.warning({
                title: '清理孤儿连接器',
                content: `将删除连接器 ${issue.connectorId}（${issue.path}）。默认仅移除挂载记录，不清空已索引语料。`,
                positiveText: '确认清理',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await knowledgeBasesApi.cleanupOrphan({
                            knowledgeBaseId: issue.knowledgeBaseId,
                            connectorId: issue.connectorId
                        });
                        message.success('孤儿连接器已清理');
                        await runReconcile();
                        await loadSources(true);
                    } catch (err) {
                        message.error('清理失败：' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };
        const rebindIssue = (issue, candidatePath) => {
            dialog.warning({
                title: '确认重绑连接器',
                content: `把连接器 ${issue.connectorId} 从「${issue.path}」重绑到「${candidatePath}」？将保留原连接器 ID 与已索引语料。`,
                positiveText: '确认重绑',
                negativeText: '取消',
                onPositiveClick: async () => {
                    try {
                        await knowledgeBasesApi.rebindConnector({
                            knowledgeBaseId: issue.knowledgeBaseId,
                            connectorId: issue.connectorId,
                            targetPath: candidatePath
                        });
                        message.success('连接器已重绑');
                        await runReconcile();
                        await loadSources(true);
                    } catch (err) {
                        message.error('重绑失败：' + (err.response?.data?.message || err.message));
                    }
                }
            });
        };

        const kbOptions = computed(() => knowledgeBases.value.map(kb => ({
            label: kb.name,
            value: kb.id
        })));

        const loadKnowledgeBases = async (silent = false) => {
            try {
                const res = await knowledgeBasesApi.getAll();
                knowledgeBases.value = (res.data || []).filter(kb => kb.enabled !== false);
            } catch (err) {
                if (!silent) console.warn('加载知识库列表失败:', err);
            }
        };

        const openLinkModal = (row) => {
            linkTargets.value = [row];
            linkKbId.value = knowledgeBases.value[0]?.id || null;
            linkModalVisible.value = true;
        };

        const openBatchLink = () => {
            const selected = sources.value.filter(
                s => checkedRowKeys.value.includes(s.name) && !isConnectorRow(s)
            );
            if (selected.length === 0) {
                message.warning('请先选择要挂载的数据源');
                return;
            }
            linkTargets.value = selected;
            linkKbId.value = knowledgeBases.value[0]?.id || null;
            linkModalVisible.value = true;
        };

        const handleLink = async () => {
            if (linkTargets.value.length === 0 || !linkKbId.value) {
                message.warning('请选择目标知识库');
                return;
            }
            linking.value = true;
            let created = 0;
            let skipped = 0;
            const failed = [];
            try {
                for (const target of linkTargets.value) {
                    try {
                        const res = await sourcesApi.link(target.name, linkKbId.value);
                        if (res.data?.status === 'already-linked') skipped += 1;
                        else created += 1;
                    } catch (err) {
                        failed.push(`${target.name}: ${err.response?.data?.error || err.message}`);
                    }
                }

                if (failed.length === 0) {
                    if (linkTargets.value.length === 1) {
                        if (created === 0) message.info('该路径已挂载到所选知识库，已跳过');
                        else message.success('挂载成功');
                    } else {
                        message.success(`批量挂载完成：新建 ${created} 个，跳过 ${skipped} 个`);
                    }
                } else {
                    message.warning(`挂载完成：成功 ${created} 个，跳过 ${skipped} 个，失败 ${failed.length} 个`);
                }

                linkModalVisible.value = false;
                checkedRowKeys.value = [];
                await loadSources(true);
            } finally {
                linking.value = false;
            }
        };

        const unlinkingKbId = ref('');
        const handleUnlink = async (sourceName, kbId) => {
            if (!sourceName || !kbId) return;
            unlinkingKbId.value = kbId;
            try {
                await sourcesApi.unlink(sourceName, kbId, 'retain');
                message.success('已解除该数据源与知识库的挂载');
                await loadSources(true);
                const refreshed = sources.value.find(s => s.name === sourceName);
                if (refreshed) {
                    linkTargets.value = [refreshed];
                }
            } catch (err) {
                message.error('解绑失败: ' + (err.response?.data?.error || err.message));
            } finally {
                unlinkingKbId.value = '';
            }
        };

        // File Manager Drawer state
        const showFileManager = ref(false);
        const fileManagerSource = ref(null);
        const handleOpenFileManager = (source) => {
            fileManagerSource.value = source;
            showFileManager.value = true;
        };

        const handleSearchSource = (source) => {
            router.push({
                path: '/file-search',
                query: {
                    source: source.name
                }
            });
        };

        // Edit state
        const editingSource = ref(null);
        const editingName = ref('');

        const newSource = ref({
            path: '',
            name: '',
            filePatterns: ''
        });
        const showFolderPicker = ref(false);
        const handleFolderSelected = (selectedPath) => {
            if (selectedPath) {
                newSource.value.path = selectedPath;
                if (!newSource.value.name) {
                    const clean = selectedPath.replace(/\\/g, '/').replace(/\/$/, '');
                    const autoName = clean.split('/').pop() || '';
                    if (autoName && autoName !== ':') {
                        newSource.value.name = autoName;
                    }
                }
            }
        };

        const selectDirectory = async () => {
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

        const formRules = {
            path: { required: true, message: '请输入文件夹路径', trigger: 'blur' }
        };

        // 知识库连接器行：数据归属知识库，源文件管理仅提供只读视图。
        // 连接器不在 config.Sources 中，/Sources/{name} 系列接口无法解析，
        // 因此写操作（编辑/探查/停用/删除）必须收敛到知识库管理。
        const CONNECTOR_TYPE = 'KnowledgeBaseConnector';
        const isConnectorRow = (row) => Boolean(row?.isConnector) || row?.type === CONNECTOR_TYPE;
        const sourceOrigin = (row) =>
            (row?.origin || 'SourceManagement') === 'SourceManagement' ? '源文件管理' : '仅知识库';

        // 带定位参数跳转：知识库页据此自动打开连接器抽屉并高亮目标连接器。
        const goToKnowledgeBases = (row) => {
            const query = {};
            const links = row?.linkedKnowledgeBases || [];
            if (links.length > 0) {
                query.kb = links[0].id;
                query.connector = links[0].connectorId;
            } else if (isConnectorRow(row)) {
                if (row.knowledgeBaseId) query.kb = row.knowledgeBaseId;
                if (row.connectorId) query.connector = row.connectorId;
            }
            if (row?.path) query.path = row.path;
            router.push({ path: '/knowledge-bases', query });
        };

        const columns = [
            {
                type: 'selection',
                disabled: (row) => isConnectorRow(row)
            },
            {
                title: '名称',
                key: 'name',
                width: 215,
                render: (row) => {
                    // 名称单行省略、标签另起一行：避免标签撑破 260px 覆盖到「路径」列
                    const renderNameCell = (tags) => h('div', {
                        style: 'display: flex; flex-direction: column; gap: 2px; min-width: 0;'
                    }, [
                        h('span', {
                            style: 'font-size: 13px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;'
                        }, row.name),
                        h(NSpace, { size: 4, align: 'center', wrap: true }, { default: () => tags })
                    ]);

                    if (isConnectorRow(row)) {
                        return renderNameCell([
                            h(NTag, { type: 'info', size: 'tiny', bordered: false }, {
                                default: () => '知识库连接器'
                            }),
                            h(NTag, { type: 'default', size: 'tiny', bordered: false }, {
                                default: () => `来源：${sourceOrigin(row)}`
                            })
                        ]);
                    }
                    const links = row.linkedKnowledgeBases || [];
                    if (links.length === 0) {
                        return renderNameCell([
                            h(NTag, { type: 'warning', size: 'tiny', bordered: false }, {
                                default: () => '未挂载'
                            })
                        ]);
                    }
                    return renderNameCell([
                        h(NTag, {
                            type: 'success',
                            size: 'tiny',
                            bordered: false,
                            style: 'cursor: pointer;',
                            title: '点击查看已挂载的知识库连接器',
                            onClick: () => goToKnowledgeBases(row)
                        }, {
                            default: () => `已挂载 ${links.length}`
                        }),
                        h(NTag, { type: 'default', size: 'tiny', bordered: false }, {
                            default: () => `来源：${sourceOrigin(row)}`
                        }),
                        driftByPath.value[row.path]
                            ? h(NTag, {
                                type: driftByPath.value[row.path].type,
                                size: 'tiny',
                                bordered: false,
                                style: 'cursor: pointer;',
                                title: '点击打开挂载漂移对账面板',
                                onClick: () => openReconcilePanel()
                            }, {
                                default: () => driftByPath.value[row.path].label
                            })
                            : null
                    ]);
                }
            },
            {
                title: '路径',
                key: 'path',
                minWidth: 130,
                ellipsis: { tooltip: true }
            },
            {
                title: '状态',
                key: 'enabled',
                width: 68,
                render: (row) => h(NTag, { type: row.enabled ? 'success' : 'default', size: 'small' }, {
                    default: () => row.enabled ? '启用' : '停用'
                })
            },
            {
                title: '文档',
                key: 'fileCount',
                width: 72,
                // 连接器行同样展示物理计数：计数已由 per-KB kb.db 聚合而来，
                // 只读行掩盖数字只会让用户以为「又没统计」。
                render: (row) => (row.fileCount != null ? row.fileCount.toLocaleString() : '-')
            },
            {
                title: '分块',
                key: 'chunkCount',
                width: 78,
                render: (row) => (row.chunkCount != null ? row.chunkCount.toLocaleString() : '-')
            },
            {
                title: '操作',
                key: 'actions',
                width: 248,
                render: (row) => {
                    const actions = [
                        h(NButton, {
                            size: 'small',
                            type: 'primary',
                            secondary: true,
                            onClick: () => handleOpenFileManager(row)
                        }, {
                            default: () => '文件'
                        }),
                        h(NButton, {
                            size: 'small',
                            type: 'info',
                            secondary: true,
                            onClick: () => handleSearchSource(row)
                        }, {
                            default: () => '搜索'
                        })
                    ];

                    if (isConnectorRow(row)) {
                        actions.push(
                            h(NButton, {
                                size: 'small',
                                type: 'info',
                                tertiary: true,
                                onClick: () => goToKnowledgeBases(row)
                            }, {
                                default: () => '去知识库管理'
                            }),
                            h(NDropdown, {
                                trigger: 'click',
                                options: [
                                    { label: '探查源结构', key: 'inspect' }
                                ],
                                onSelect: (key) => {
                                    if (key === 'inspect') handleInspectSource(row);
                                }
                            }, {
                                default: () => h(NButton, { size: 'small', quaternary: true }, { default: () => '⋯' })
                            })
                        );
                    } else {
                        actions.push(
                            h(NButton, {
                                size: 'small',
                                type: 'primary',
                                tertiary: true,
                                onClick: () => openLinkModal(row)
                            }, {
                                default: () => '挂载'
                            }),
                            h(NDropdown, {
                                trigger: 'click',
                                options: [
                                    { label: '编辑', key: 'edit' },
                                    { label: '探查', key: 'inspect' },
                                    { label: row.enabled ? '停用' : '启用', key: 'toggle' },
                                    { type: 'divider', key: 'd1' },
                                    { label: '删除', key: 'delete' }
                                ],
                                onSelect: (key) => {
                                    if (key === 'edit') handleEdit(row);
                                    else if (key === 'inspect') handleInspectSource(row);
                                    else if (key === 'toggle') handleToggle(row);
                                    else if (key === 'delete') handleDelete(row);
                                }
                            }, {
                                default: () => h(NButton, { size: 'small', quaternary: true }, { default: () => '更多 ▾' })
                            })
                        );
                    }

                    return h(NSpace, { size: 4, wrap: false }, { default: () => actions });
                }
            }
        ];

        const loadSources = async (silent = false) => {
            if (!silent) loading.value = true;
            try {
                const response = await sourcesApi.getAll();
                sources.value = response.data;
            }
            catch (error) {
                if (!silent) message.error('加载源列表失败');
            }
            finally {
                if (!silent) loading.value = false;
            }
        };

        // 挂载下拉的知识库选项必须与知识库页保持同步：
        // 本视图被 keep-alive 缓存，创建/删除知识库不会重建实例，故每次激活都静默重拉。
        const refreshSourceAndKbOptions = async () => {
            await Promise.all([loadSources(true), loadKnowledgeBases(true)]);
        };

        const handleCreateSource = async () => {
            try {
                await formRef.value?.validate();
            }
            catch {
                return;
            }
            creating.value = true;
            try {
                const patterns = newSource.value.filePatterns
                    ? newSource.value.filePatterns.split(/[,;\n]/).map(p => p.trim()).filter(Boolean)
                    : undefined;
                await sourcesApi.create({
                    path: newSource.value.path,
                    name: newSource.value.name || undefined,
                    filePatterns: patterns && patterns.length > 0 ? patterns : undefined
                });
                message.success('源添加成功！可在【知识库管理】中将其挂载为连接器');
                resetForm();
                await loadSources();
            }
            catch (error) {
                const err = error;
                const msg = err.response?.data?.error || '添加源失败';
                message.error(msg);
            }
            finally {
                creating.value = false;
            }
        };

        const resetForm = () => {
            newSource.value = { path: '', name: '', filePatterns: '' };
            formRef.value?.restoreValidation();
        };

        const handleToggle = async (source) => {
            try {
                await sourcesApi.toggle(source.name, !source.enabled);
                message.success(source.enabled ? '已停用' : '已启用');
                await loadSources();
            }
            catch (error) {
                message.error(error.response?.data?.error || error.message || '操作失败');
            }
        };

        const handleInspectSource = async (source) => {
            const loadingMsg = message.loading(`正在探查数据源 "${source.name}" 的物理文件...`, { duration: 0 });
            try {
                const response = await sourcesApi.scan(source.name);
                loadingMsg.destroy();
                const res = response.data;
                const scanComplete = res.isComplete !== false;
                const countDifference = scanComplete && Number.isInteger(source.fileCount)
                    ? source.fileCount - res.totalFiles
                    : null;
                const extSummary = Object.entries(res.extensions || {})
                    .map(([ext, count]) => `${ext} (${count}个)`)
                    .join(', ') || '无';
                const diskExtSummary = Object.entries(res.diskExtensions || {})
                    .map(([ext, count]) => `${ext} (${count}个)`)
                    .join(', ') || '无';

                const fileItems = (res.files || []).slice(0, 30).map(f =>
                    h('div', { style: 'font-size: 12px; display: flex; justify-content: space-between; padding: 3px 0; border-bottom: 1px dashed rgba(128,128,128,0.15);' }, [
                        h('span', { style: 'overflow: hidden; text-overflow: ellipsis; white-space: nowrap; max-width: 420px;' }, `📄 ${f.path}`),
                        h('span', { style: 'color: #888; margin-left: 8px;' }, `${(f.size / 1024).toFixed(1)} KB`)
                    ])
                );

                dialog.info({
                    title: `物理探查报告 - ${source.name}`,
                    style: { width: '620px', maxWidth: '92vw' },
                    content: () => h('div', { style: 'display: flex; flex-direction: column; gap: 10px; margin-top: 8px;' }, [
                        h('div', { style: 'background: rgba(128,128,128,0.06); padding: 8px 12px; border-radius: 6px; font-size: 13px;' }, [
                            h('div', `📂 物理路径: ${source.path}`),
                            h('div', `🎯 匹配规则: ${Array.isArray(source.filePatterns) ? source.filePatterns.join(', ') : (source.filePatterns || '*.md, *.txt')}`),
                            h('div', { style: 'margin-top: 4px; font-weight: bold; color: ' + (scanComplete ? '#18a058' : '#d03050') }, `📊 ${res.message || (res.totalFiles + ' 个文件匹配')}`)
                        ]),
                        h('div', { style: 'font-size: 12px;' }, [
                            h('div', `磁盘总文件数: ${res.totalDiskFiles ?? res.totalFiles} 个 (包含的所有后缀: ${diskExtSummary})`),
                            h('div', `规则匹配文件数: ${res.totalFiles} 个 (匹配的后缀: ${extSummary})`),
                            Number.isInteger(source.fileCount)
                                ? h('div', `列表索引文档数 ${source.fileCount.toLocaleString()} 条`)
                                : null,
                            countDifference != null
                                ? h('div', `索引文档数减去匹配文件数为 ${countDifference.toLocaleString()}`)
                                : null,
                            ...(!scanComplete ? (res.errors || []).slice(0, 3).map(error => h('div', error)) : [])
                        ]),
                        res.files && res.files.length > 0 ? h('div', [
                            h('div', { style: 'font-size: 12px; font-weight: bold; margin-bottom: 4px;' }, `匹配文件预览 (前 ${fileItems.length} 个):`),
                            h('div', { style: 'max-height: 200px; overflow-y: auto; background: rgba(128,128,128,0.04); padding: 6px 10px; border-radius: 4px;' }, fileItems)
                        ]) : null
                    ]),
                    positiveText: '关闭'
                });
            } catch (err) {
                loadingMsg.destroy();
                message.error(err.response?.data?.error || err.message || '探查失败');
            }
        };

        const handleEdit = (source) => {
            editingSource.value = source;
            const currentPatterns = Array.isArray(source.filePatterns) ? source.filePatterns.join(', ') : (source.filePatterns || '');
            const editingPatterns = ref(currentPatterns);
            dialog.create({
                title: `编辑数据源配置 - ${source.name}`,
                content: () => h('div', { style: 'display: flex; flex-direction: column; gap: 12px; margin-top: 8px;' }, [
                    h('div', [
                        h(NText, { depth: '3', style: 'font-size: 12px; display: block; margin-bottom: 4px;' }, '数据源名称（系统内唯一标识，不支持重命名）：'),
                        h(NInput, { value: source.name, disabled: true })
                    ]),
                    h('div', [
                        h(NText, { depth: '3', style: 'font-size: 12px; display: block; margin-bottom: 4px;' }, '文件匹配规则（以逗号或分号分隔，留空使用默认 *.md, *.txt）：'),
                        h(NInput, {
                            value: editingPatterns.value,
                            onUpdateValue: (val) => { editingPatterns.value = val; },
                            placeholder: '例如: *.md, *.txt'
                        })
                    ])
                ]),
                positiveText: '保存配置',
                negativeText: '取消',
                onPositiveClick: async () => {
                    const patterns = editingPatterns.value
                        .split(/[,;\n]/)
                        .map(p => p.trim())
                        .filter(Boolean);
                    try {
                        await sourcesApi.update(source.name, {
                            filePatterns: patterns.length > 0 ? patterns : []
                        });
                        message.success('数据源配置已更新');
                        await loadSources();
                    }
                    catch (error) {
                        message.error(error.response?.data?.error || '更新失败');
                        return false;
                    }
                }
            });
        };

        const handleDelete = (source) => {
            const deleteDataRef = ref(true);
            dialog.warning({
                title: `删除源 "${source.name}"`,
                content: () => h('div', { style: 'margin-top: 8px;' }, [
                    h('p', { style: 'margin-bottom: 12px; color: #d03050; font-size: 13px;' }, '注意：删除后配置将无法恢复。请选择清理范围：'),
                    h(NRadioGroup, {
                        value: deleteDataRef.value,
                        'onUpdate:value': (val) => { deleteDataRef.value = val; }
                    }, {
                        default: () => h(NSpace, { vertical: true }, {
                            default: () => [
                                h(NRadio, { value: true }, { default: () => '删除源配置 + 清空关联历史切片（推荐）' }),
                                h(NRadio, { value: false }, { default: () => '仅删除源配置（保留已有文件数据）' })
                            ]
                        })
                    })
                ]),
                positiveText: '确认删除',
                negativeText: '取消',
                onPositiveClick: async () => {
                    const deleteData = deleteDataRef.value;
                    try {
                        await sourcesApi.delete(source.name, deleteData);
                        message.success(deleteData ? `"${source.name}" 及其数据已全部删除` : `"${source.name}" 配置已删除`);
                        await loadSources();
                    }
                    catch (error) {
                        const data = error.response?.data;
                        if (error.response?.status === 409 && data?.code === 'SourceLinkedToKnowledgeBases') {
                            const kbs = (data.linkedKnowledgeBases || []).map(k => k.name).join('、');
                            dialog.warning({
                                title: '该源已挂载到知识库',
                                content: `「${source.name}」已挂载到 ${data.linkedKnowledgeBases?.length || 0} 个知识库：${kbs}。是否一并解绑并删除该源？`,
                                positiveText: '一并解绑并删除',
                                negativeText: '取消',
                                onPositiveClick: async () => {
                                    try {
                                        await sourcesApi.delete(source.name, deleteData, true);
                                        message.success(`"${source.name}" 及其关联已删除`);
                                        await loadSources();
                                    } catch (err2) {
                                        message.error(err2.response?.data?.error || err2.message || '删除失败');
                                    }
                                }
                            });
                            return;
                        }
                        message.error(data?.error || error.message || '删除失败');
                    }
                },
                onNegativeClick: () => {
                    // 安全取消
                }
            });
        };

        let unbindSources = null;
        let unbindKbOptions = null;
        onMounted(async () => {
            syncFromRoute();
            await refreshSourceAndKbOptions();
            loadLatestDrift();
            try {
                await JobCenter.initialize();
                unbindSources = JobCenter.registerRefresher('sources', () => loadSources(true));
                unbindKbOptions = JobCenter.registerRefresher('knowledge_bases', () => loadKnowledgeBases(true));
            } catch (err) {
                console.warn('JobCenter 初始化失败:', err);
            }
        });

        onUnmounted(() => {
            unbindSources?.();
            unbindKbOptions?.();
        });

        onActivated(() => {
            syncFromRoute();
            refreshSourceAndKbOptions();
            loadLatestDrift();
        });

        const __returned__ = {
            isMobile,
            router, route, isDesktop, selectDirectory, showFolderPicker, handleFolderSelected,
            message, dialog, formRef, loading, creating, sources, editingSource, editingName,
            newSource, formRules, columns, loadSources, handleCreateSource, resetForm,
            loadKnowledgeBases, refreshSourceAndKbOptions,
            handleToggle, handleEdit, handleInspectSource, handleDelete, showFileManager,
            knowledgeBases, kbOptions, linkModalVisible, linkTargets, linkKbId, linking, unlinkingKbId,
            checkedRowKeys, openLinkModal, openBatchLink, handleLink, handleUnlink,
            fileManagerSource, handleOpenFileManager, handleSearchSource,
            highlightedPath, rowProps, syncFromRoute, goToKnowledgeBases, sourceOrigin,
            showReconcilePanel, reconcileReport, reconcileIssues, reconcileLoading,
            openReconcilePanel, runReconcile, cleanupOrphanIssue, rebindIssue,
            driftKindLabel, driftKindType, driftByPath, loadLatestDrift,
            get FolderPickerModal() { return FolderPickerModal; },
            get SourceFileManagerDrawer() { return SourceFileManagerDrawer; },
            get NButton() { return NButton; },
            get NSpace() { return NSpace; },
            get NTag() { return NTag; },
            get NPopconfirm() { return NPopconfirm; },
            get NInput() { return NInput; },
            get NInputGroup() { return NInputGroup; },
            get NAlert() { return NAlert; },
            get NCard() { return NCard; },
            get NForm() { return NForm; },
            get NFormItem() { return NFormItem; },
            get NDataTable() { return NDataTable; },
            get NModal() { return NModal; },
            get NSelect() { return NSelect; }
        };
        return __returned__;
    }
});

component.template = `
  <n-space vertical :size="20">
    <!-- Architecture Notice Banner -->
    <n-alert type="info" title="知识库架构升级提示">
      系统已全面升级为多知识库物理隔离架构。数据源现作为连接器挂载于各独立知识库中。如需执行增量同步、重建切片或管理向量索引，请前往
      <n-button text type="primary" style="font-weight: bold; margin-left: 4px;" @click="router.push('/knowledge-bases')">
        知识库管理
      </n-button>
      。列表中标记为「知识库连接器」的行仅支持只读浏览，其索引、切片与生命周期管理请前往知识库管理操作。
    </n-alert>

    <!-- Add Source -->
    <n-card title="添加数据源">
      <n-space vertical>
        <n-form
          ref="formRef"
          :model="newSource"
          :rules="formRules"
          label-placement="left"
          label-width="80"
        >
          <n-form-item :label="isDesktop ? '本机目录' : '服务器目录'" path="path">
            <n-input-group style="width: 100%;">
              <n-input v-model:value="newSource.path" placeholder="输入文件夹绝对路径（必填）" />
              <n-button secondary type="primary" @click="selectDirectory">选择文件夹</n-button>
            </n-input-group>
          </n-form-item>
          <n-form-item label="名称">
            <n-input v-model:value="newSource.name" placeholder="输入源名称（可选，默认使用文件夹名）" />
          </n-form-item>
          <n-form-item label="文件规则" feedback="默认 *.md, *.txt。多个规则用逗号分隔，例如 *.c, *.py。">
            <n-input v-model:value="newSource.filePatterns" placeholder="文件匹配后缀（可选）" />
          </n-form-item>
          <n-space>
            <n-button type="primary" :loading="creating" @click="handleCreateSource">
              添加
            </n-button>
            <n-button @click="resetForm">重置</n-button>
          </n-space>
        </n-form>
      </n-space>
    </n-card>

    <!-- Sources Table -->
    <n-card title="数据源列表">
      <template #header-extra>
        <n-space align="center" :size="8">
          <n-button
            v-if="checkedRowKeys.length > 0"
            size="small"
            type="primary"
            secondary
            @click="openBatchLink"
          >
            批量挂载 ({{ checkedRowKeys.length }})
          </n-button>
          <n-button size="small" @click="openReconcilePanel">
            漂移检查
            <template v-if="reconcileIssues.length > 0" #icon>
              <n-tag size="tiny" type="warning" :bordered="false" round>{{ reconcileIssues.length }}</n-tag>
            </template>
          </n-button>
          <n-button size="small" :loading="loading" @click="refreshSourceAndKbOptions">
            刷新
          </n-button>
        </n-space>
      </template>
      <n-alert v-if="highlightedPath" type="success" :show-icon="false" style="margin-bottom: 10px;">
        已从知识库管理定位到源路径：<n-text code>{{ highlightedPath }}</n-text>
      </n-alert>
      <mobile-card-list
        v-if="isMobile"
        :columns="columns"
        :data="sources"
        :loading="loading"
        :row-key="(row) => row.name"
        :row-props="rowProps"
        title-key="name"
        empty-text="暂无源"
      />
      <n-data-table
        v-else
        :scroll-x="880"
        :columns="columns"
        :data="sources"
        :loading="loading"
        :bordered="false"
        :row-key="(row) => row.name"
        :row-props="rowProps"
        v-model:checked-row-keys="checkedRowKeys"
      />
    </n-card>

    <!-- Folder Picker Modal for Web Mode -->
    <folder-picker-modal
      v-model:show="showFolderPicker"
      :initial-path="newSource.path"
      @select="handleFolderSelected"
    />

    <!-- Source File Manager Drawer -->
    <source-file-manager-drawer
      v-model:show="showFileManager"
      :source="fileManagerSource"
      @file-changed="() => loadSources(true)"
    />

    <!-- 挂载到知识库 -->
    <n-modal
      v-model:show="linkModalVisible"
      preset="card"
      title="挂载到知识库"
      style="width: 440px; max-width: 95vw"
      :bordered="false"
    >
      <n-space vertical :size="12">
        <n-text depth="3" style="font-size: 13px">
          {{ linkTargets.length === 1 ? '源路径：' + linkTargets[0].path : '已选择 ' + linkTargets.length + ' 个数据源' }}
        </n-text>
        <div v-if="linkTargets.length === 1 && linkTargets[0]?.linkedKnowledgeBases?.length">
          <n-text depth="3" style="font-size: 12px; display: block; margin-bottom: 6px;">当前已挂载知识库：</n-text>
          <n-space size="small" style="flex-wrap: wrap;">
            <n-tag
              v-for="lk in linkTargets[0].linkedKnowledgeBases"
              :key="lk.id"
              size="small"
              type="info"
              closable
              @close="handleUnlink(linkTargets[0].name, lk.id)"
            >
              {{ lk.name || lk.id }}
            </n-tag>
          </n-space>
        </div>
        <n-select
          v-model:value="linkKbId"
          :options="kbOptions"
          placeholder="选择目标知识库"
        />
        <n-text depth="3" style="font-size: 12px">
          同一路径可挂载到多个知识库；同一知识库内重复挂载会自动跳过。
        </n-text>
      </n-space>
      <template #footer>
        <n-space justify="end">
          <n-button @click="linkModalVisible = false">取消</n-button>
          <n-button type="primary" :loading="linking" @click="handleLink">确定挂载</n-button>
        </n-space>
      </template>
    </n-modal>

    <!-- 挂载漂移对账（P2）：只读报告 + 逐项确认的清理/重绑 -->
    <n-modal
      v-model:show="showReconcilePanel"
      preset="card"
      title="挂载漂移对账"
      style="width: 880px; max-width: 95vw"
      :bordered="false"
    >
      <n-space vertical :size="12">
        <n-alert type="info" :show-icon="false">
          以「连接器为事实来源、源为投影」进行对账。首版只报告不自动修改；清理孤儿与路径重绑均需逐项确认。
        </n-alert>
        <n-space align="center" :size="8">
          <n-button size="small" :loading="reconcileLoading" @click="runReconcile">重新对账</n-button>
          <n-text v-if="reconcileReport" depth="3" style="font-size: 12px;">
            知识库 {{ reconcileReport.knowledgeBaseCount }} · 连接器 {{ reconcileReport.connectorCount }} · 源 {{ reconcileReport.sourceCount }}
            ｜ 孤儿 {{ reconcileReport.orphanedCount }} · 未挂载 {{ reconcileReport.unlinkedCount }} · 可重绑 {{ reconcileReport.driftedCount }}
          </n-text>
        </n-space>
        <n-spin :show="reconcileLoading">
          <n-list v-if="reconcileIssues.length > 0" bordered>
            <n-list-item v-for="issue in reconcileIssues" :key="issue.path + (issue.connectorId || '')">
              <n-space vertical :size="6">
                <n-space align="center" :size="8">
                  <n-tag size="small" :type="driftKindType(issue.kind)" :bordered="false">
                    {{ driftKindLabel(issue.kind) }}
                  </n-tag>
                  <n-text style="font-size: 12px; word-break: break-all;">{{ issue.path }}</n-text>
                </n-space>
                <n-text depth="3" style="font-size: 12px;">{{ issue.message }}</n-text>
                <n-text v-if="issue.knowledgeBaseName" depth="3" style="font-size: 12px;">
                  知识库：{{ issue.knowledgeBaseName }}
                </n-text>
                <n-space v-if="issue.kind === 'Drifted' && issue.rebindCandidates && issue.rebindCandidates.length > 0" align="center" :size="6">
                  <n-button
                    v-for="candidate in issue.rebindCandidates"
                    :key="candidate"
                    size="tiny"
                    type="primary"
                    secondary
                    @click="rebindIssue(issue, candidate)"
                  >
                    重绑到 {{ candidate }}
                  </n-button>
                </n-space>
                <n-space :size="6">
                  <n-button v-if="issue.kind === 'Orphaned' && issue.connectorId" size="tiny" type="error" secondary @click="cleanupOrphanIssue(issue)">
                    一键清理
                  </n-button>
                  <n-button v-if="issue.kind === 'Unlinked'" size="tiny" @click="goToKnowledgeBases({ path: issue.path })">
                    去挂载
                  </n-button>
                </n-space>
              </n-space>
            </n-list-item>
          </n-list>
          <n-empty v-else description="未检测到挂载漂移" />
        </n-spin>
      </n-space>
    </n-modal>
  </n-space>
`;

export default component;
