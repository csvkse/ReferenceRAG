import { defineComponent, ref, watch } from 'vue';
import { useMessage } from 'naive-ui';
import { usePanel } from '../services/workbenchSession.js';
import { createWorkbenchApi } from '../services/workbenchApi.js';

const ExplorerWorkbenchPanel = defineComponent({
    name: 'ExplorerWorkbenchPanel',
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] },
        defaultKbId: { type: String, default: '' }
    },
    setup(props) {
        const message = useMessage();
        const activeTab = ref('tree');
        const kbId = ref(props.defaultKbId || '');
        const docId = ref('');
        const pathPrefix = ref('');

        // Tab 1: Metadata & Multi-Project Tree
        const treeLoading = ref(false);
        const treeRoot = ref(null);

        // Tab 2: 0-Token Census & Domain Profile
        const censusLoading = ref(false);
        const presetOptions = ref([]);
        const preset = ref('character');
        const granularity = ref('chapter');
        const terms = ref('');
        const binSize = ref(500);
        const domainProfile = ref('auto');
        const censusResult = ref(null);
        const domainResult = ref(null);

        // Tab 3: Code CallGraph & Foreshadowing
        const extraLoading = ref(false);
        const symbol = ref('');
        const callGraphResult = ref(null);
        const foreshadowTerms = ref('');
        const foreshadowResult = ref(null);

        const records = ref(null);
        const recordsLoading = ref(false);
        const recordKind = ref('notes');
        const versions = new Map();
        function invalidate(busy, ...results) {
            if (busy === treeLoading) reader.release('metadata-tree');
            if (busy === censusLoading) { reader.release('census'); reader.release('domain'); }
            if (busy === extraLoading) { reader.release('callgraph'); reader.release('foreshadow'); }
            versions.set(busy, (versions.get(busy) ?? 0) + 1);
            busy.value = false;
            for (const result of results) result.value = null;
        }
        const reset = () => {
            reader.clear();
            invalidate(recordsLoading, records);
            invalidate(treeLoading, treeRoot);
            invalidate(censusLoading, censusResult, domainResult);
            invalidate(extraLoading, callGraphResult, foreshadowResult);
        };
        const { reader, observe } = usePanel(props, reset);
        const api = createWorkbenchApi(reader);
        watch(() => props.defaultKbId, v => { kbId.value = v || ''; });
        watch(kbId, () => { docId.value = ''; }, { flush: 'sync' });
        watch(kbId, reset, { flush: 'sync' });
        watch(pathPrefix, () => invalidate(treeLoading, treeRoot), { flush: 'sync' });
        watch([docId, terms, preset, granularity, binSize, domainProfile],
            () => invalidate(censusLoading, censusResult, domainResult), { flush: 'sync' });
        watch([docId, symbol, binSize, foreshadowTerms],
            () => invalidate(extraLoading, callGraphResult, foreshadowResult), { flush: 'sync' });
        observe(cleanup => {
            cleanup(reset);
            api.listPresets().then(list => {
                presetOptions.value = list.map(p => ({
                    label: `[${p.Category || p.category}] ${p.DisplayName || p.displayName}`,
                    value: p.PresetId || p.presetId
                }));
            }).catch(e => { if (e.name !== 'AbortError') message.error('预设加载失败'); });
        });

        async function execute(busy, actions) {
            if (busy.value) return;
            busy.value = true;
            const version = versions.get(busy);
            await Promise.allSettled(actions.map(async ([target, load, label]) => {
                target.value = null;
                try {
                    const data = await load();
                    if (version === versions.get(busy)) target.value = data;
                } catch (e) {
                    if (version === versions.get(busy) && e.name !== 'AbortError') message.error(label + '失败 · ' + e.message);
                }
            }));
            if (version === versions.get(busy)) busy.value = false;
        }
        const loadRecords = kind => {
            if (!kbId.value) return message.warning('请先选择知识库');
            if (recordsLoading.value) return;
            recordKind.value = kind;
            return execute(recordsLoading, [[records, () => api.records(kbId.value, kind), '记录查询']]);
        };
        const loadTree = () => {
            if (!kbId.value) return message.warning('请先选择知识库');
            return execute(treeLoading, [[treeRoot, async () => {
                const data = await api.getMetadataTree(kbId.value, pathPrefix.value.trim(), 3);
                return (data.Roots ?? data.roots ?? [])[0] ?? null;
            }, '项目树']]);
        };
        const runZeroTokenExplore = () => {
            if (!kbId.value || !docId.value.trim()) return message.warning('请填写知识库与文档 ID');
            return execute(censusLoading, [
                [censusResult, () => api.runCensus(kbId.value, docId.value.trim(), {
                    preset: preset.value, terms: terms.value.trim(), granularity: granularity.value, binSize: binSize.value
                }), '普查'],
                [domainResult, () => api.analyzeDomain(kbId.value, docId.value.trim(), domainProfile.value), '画像']
            ]);
        };
        const runCallGraph = () => {
            if (!kbId.value || !symbol.value.trim()) return message.warning('请选择知识库并填写符号');
            return execute(extraLoading, [[callGraphResult,
                () => api.analyzeCallGraph(kbId.value, symbol.value.trim()), '调用链']]);
        };
        const runForeshadow = () => {
            if (!kbId.value || !docId.value.trim() || !foreshadowTerms.value.trim()) return message.warning('请填写知识库、文档 ID 与追踪词表');
            return execute(extraLoading, [[foreshadowResult,
                () => api.checkForeshadowing(kbId.value, docId.value.trim(), foreshadowTerms.value.trim(), binSize.value), '伏笔追踪']]);
        };

        return {
            records, recordsLoading, recordKind, loadRecords, activeTab, kbId, docId, pathPrefix, treeLoading, treeRoot,
            censusLoading, presetOptions, preset, granularity, terms, binSize, domainProfile, censusResult, domainResult,
            extraLoading, symbol, callGraphResult, foreshadowTerms, foreshadowResult,
            loadTree, runZeroTokenExplore, runCallGraph, runForeshadow
        };
    },
    template: `
          <n-space vertical :size="12">
            <n-space :size="8" style="width: 100%">
              <n-select v-model:value="kbId" :options="kbOptions" placeholder="选择知识库" size="small" style="min-width: 160px; max-width: 100%" clearable />
              <n-input v-model:value="docId" placeholder="可选：文档 ID (单文档普查/画像)" size="small" style="min-width: 160px; max-width: 100%" />
            </n-space>

            <n-tabs v-model:value="activeTab" type="line" size="small">
              <n-tab-pane name="tree" tab="项目与元信息树">
                <n-space vertical :size="10">
                  <n-space :size="8">
                    <n-input v-model:value="pathPrefix" placeholder="可选：目录路径前缀（如 Vue 或 C#）" size="small" style="min-width: 180px; max-width: 100%" />
                    <n-button size="small" type="primary" :loading="treeLoading" @click="loadTree">扫描项目树</n-button>
                  </n-space>
                  <n-card v-if="treeRoot" size="small" :title="(treeRoot.Name || treeRoot.name) + ' · 文档 ' + (treeRoot.DocCount || treeRoot.docCount) + ' · 嵌套项目 ' + (treeRoot.NestedProjectCount || treeRoot.nestedProjectCount || 0)">
                    <n-space vertical :size="6">
                      <div v-for="c in (treeRoot.Children || treeRoot.children || []).slice(0, 20)" :key="c.Id || c.id" style="display:flex; justify-content:space-between; font-size:12px; padding:6px; border-radius:6px; background:rgba(128,128,128,0.08)">
                        <span>
                          <strong>{{ c.Name || c.name }}</strong>
                          <n-tag v-if="c.IsProjectRoot || c.isProjectRoot" size="tiny" type="success" style="margin-left:6px">{{ c.ProjectStack || c.projectStack }} ({{ c.MarkerFile || c.markerFile }})</n-tag>
                        </span>
                        <span style="opacity:0.8">文件 {{ c.DocCount || c.docCount }} · 嵌套项目 {{ c.NestedProjectCount || c.nestedProjectCount || 0 }}</span>
                      </div>
                    </n-space>
                  </n-card>
                </n-space>
              </n-tab-pane>

              <n-tab-pane name="census" tab="0-Token 普查与画像">
                <n-space vertical :size="10">
                  <n-space :size="8">
                    <n-select v-model:value="preset" :options="presetOptions" size="small" style="width: 260px" placeholder="选择20内置预设" />
                    <n-select v-model:value="granularity" size="small" style="width: 115px" :options="[
                      { label: '按卷', value: 'volume' },
                      { label: '按章', value: 'chapter' },
                      { label: '按切片', value: 'chunk' },
                      { label: '按段落', value: 'paragraph' }
                    ]" />
                    <n-select v-model:value="domainProfile" size="small" style="width: 115px" :options="[
                      { label: '自动品类', value: 'auto' },
                      { label: '小说文笔', value: 'novel' },
                      { label: '合同风险', value: 'contract' },
                      { label: 'CSV画像', value: 'csv' },
                      { label: '官方文档', value: 'official_doc' }
                    ]" />
                  </n-space>
                  <n-space :size="8">
                    <n-input v-model:value="terms" placeholder="可选：自定义词表（逗号分隔，覆写预设）" size="small" style="min-width: 180px; max-width: 100%" />
                    <n-button size="small" type="primary" :loading="censusLoading" @click="runZeroTokenExplore">执行探索</n-button>
                  </n-space>
                  <n-card v-if="domainResult" size="small" :title="'领域画像 (' + (domainResult.DetectedProfile || domainResult.detectedProfile) + ')'">
                    <div v-for="(h, idx) in (domainResult.Highlights || domainResult.highlights || [])" :key="idx" style="font-size:12px; margin-bottom:4px">• {{ h }}</div>
                  </n-card>
                  <n-card v-if="censusResult" size="small" :title="'时间轴普查 Top ' + (censusResult.TopEntities || censusResult.topEntities || []).length">
                    <n-space vertical :size="6">
                      <div v-for="e in (censusResult.TopEntities || censusResult.topEntities || [])" :key="e.Name || e.name" style="font-size:12px; padding:6px; border-radius:6px; background:rgba(128,128,128,0.08)">
                        <strong>{{ e.Name || e.name }}</strong> · {{ e.ChapterCount || e.chapterCount }} 单元 / {{ e.MentionCount || e.mentionCount }} 次 · 高光: {{ e.PeakRange || e.peakRange }}
                      </div>
                    </n-space>
                  </n-card>
                </n-space>
              </n-tab-pane>

              <n-tab-pane name="linkage" tab="调用链与伏笔追踪">
                <n-space vertical :size="10">
                  <n-card size="small" title="代码方法调用链 (CallGraph)">
                    <n-space :size="8">
                      <n-input v-model:value="symbol" placeholder="输入方法/类符号名（如 GetAsync）" size="small" style="min-width: 180px; max-width: 100%" />
                      <n-button size="small" type="primary" secondary :loading="extraLoading" @click="runCallGraph">查影响半径</n-button>
                    </n-space>
                    <div v-if="callGraphResult" style="margin-top:8px; font-size:12px">
                      <div>调用方: {{ (callGraphResult.DirectCallers || callGraphResult.directCallers || []).length }} · 影响文件: {{ (callGraphResult.ImpactedFiles || callGraphResult.impactedFiles || []).length }}</div>
                      <div v-for="f in (callGraphResult.ImpactedFiles || callGraphResult.impactedFiles || []).slice(0, 6)" :key="f" style="opacity:0.8">• {{ f }}</div>
                    </div>
                  </n-card>
                  <n-card size="small" title="伏笔 / 概念生命周期检测">
                    <n-space :size="8">
                      <n-input v-model:value="foreshadowTerms" placeholder="逗号分隔词表（如 黄金圣龙,动力装甲,玫瑰）" size="small" style="min-width: 180px; max-width: 100%" />
                      <n-button size="small" type="primary" secondary :loading="extraLoading" @click="runForeshadow">生命周期检测</n-button>
                    </n-space>
                    <n-space v-if="foreshadowResult" vertical :size="6" style="margin-top:8px">
                      <div v-for="it in (foreshadowResult.Items || foreshadowResult.items || [])" :key="it.Term || it.term" style="font-size:12px; display:flex; justify-content:space-between">
                        <span><strong>{{ it.Term || it.term }}</strong> ({{ it.Curve || it.curve }})</span>
                        <n-tag size="tiny" :type="(it.LifecycleState || it.lifecycleState) === 'UnresolvedEarly' ? 'warning' : 'success'">{{ it.LifecycleState || it.lifecycleState }}</n-tag>
                      </div>
                    </n-space>
                  </n-card>
                </n-space>
              </n-tab-pane>
              <n-tab-pane name="records" tab="笔记与反馈">
                <n-space vertical>
                  <n-space>
                    <n-button :disabled="recordsLoading" @click="loadRecords('notes')">查看评分笔记</n-button>
                    <n-button :disabled="recordsLoading" @click="loadRecords('feedback')">查看检索反馈</n-button>
                  </n-space>
                  <n-text v-if="recordsLoading">加载中…</n-text>
                  <template v-if="records">
                    <n-text>{{ recordKind === 'notes' ? '评分笔记' : '检索反馈' }} · 共 {{ records.TotalCount ?? records.totalCount }} 条，最多显示 20 条</n-text>
                    <n-card v-for="row in (records.Items ?? records.items)" :key="row.Id ?? row.id" size="small">
                      <strong>{{ row.Label ?? row.label }} · {{ row.Rating ?? row.rating }}</strong>
                      <div>{{ row.TargetId ?? row.targetId }}</div>
                      <div>{{ row.Note ?? row.note }}</div>
                    </n-card>
                  </template>
                </n-space>
              </n-tab-pane>
            </n-tabs>
          </n-space>

    `
});

export default ExplorerWorkbenchPanel;
