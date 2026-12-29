import { defineComponent, ref, watch } from 'vue';
import { useMessage } from 'naive-ui';
import { ragFetch as fetch } from '/core/transport/index.js';
import { API_URL } from '/app/config/env.js';

const RulesCenterDrawer = defineComponent({
    name: 'RulesCenterDrawer',
    props: {
        show: { type: Boolean, default: false }
    },
    emits: ['update:show'],
    setup(props) {
        const message = useMessage();
        const loading = ref(false);
        const snapshotVersion = ref(0);
        const rules = ref([]);
        const filterNs = ref('');

        const testKind = ref('regex');
        const testPayload = ref('^\\s*(Chapter\\s+\\d+[^\\r\\n]{0,30})');
        const testSample = ref('Chapter 1: Intro\nHello world\nChapter 2: Deep Dive');
        const testResult = ref(null);

        const loadRules = async () => {
            loading.value = true;
            try {
                const q = filterNs.value ? `?ns=${encodeURIComponent(filterNs.value)}` : '';
                const res = await fetch(`${API_URL}/rules${q}`);
                if (res.ok) {
                    const data = await res.json();
                    snapshotVersion.value = data.snapshotVersion || 0;
                    rules.value = data.items || [];
                }
            } catch (e) {
                message.error(`加载规则失败: ${e.message}`);
            } finally {
                loading.value = false;
            }
        };

        watch(() => props.show, (v) => { if (v) loadRules(); });

        const runSandboxTest = async () => {
            try {
                const res = await fetch(`${API_URL}/rules/test`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ ruleKind: testKind.value, payload: testPayload.value, sampleText: testSample.value })
                });
                testResult.value = await res.json();
            } catch (e) {
                message.error(`试跑失败: ${e.message}`);
            }
        };

        const exportRules = async () => {
            try {
                const res = await fetch(`${API_URL}/rules/export`);
                const data = await res.json();
                await navigator.clipboard?.writeText(JSON.stringify(data.rules || [], null, 2));
                message.success(`已导出 ${(data.rules || []).length} 条规则到剪贴板`);
            } catch (e) {
                message.error(`导出失败: ${e.message}`);
            }
        };

        return {
            loading, snapshotVersion, rules, filterNs, testKind, testPayload, testSample, testResult,
            loadRules, runSandboxTest, exportRules
        };
    },
    template: `
      <n-drawer :show="show" @update:show="$emit('update:show', $event)" width="min(600px, 100vw)" placement="right">
        <n-drawer-content :title="'动态规则与字典中心 (Snapshot v' + snapshotVersion + ')'" closable>
          <n-space vertical :size="12">
            <n-space align="center" :size="8">
              <n-select v-model:value="filterNs" @update:value="loadRules" size="small" style="width: 210px" clearable placeholder="按命名空间过滤" :options="[
                { label: 'structure.boundary (结构边界)', value: 'structure.boundary' },
                { label: 'project.markers (项目与清单标记)', value: 'project.markers' },
                { label: 'prompt.templates (AI 提示词模板)', value: 'prompt.templates' },
                { label: 'nlp.stopwords (停用词/白名单)', value: 'nlp.stopwords' },
                { label: 'domain.lexicon (领域词典)', value: 'domain.lexicon' },
                { label: 'security.redaction (安全脱敏)', value: 'security.redaction' },
                { label: 'ingest.extensions (入库后缀白名单)', value: 'ingest.extensions' },
                { label: 'ingest.ignore (忽略黑名单)', value: 'ingest.ignore' },
                { label: 'classifier.profile (品类判定)', value: 'classifier.profile' },
                { label: 'search.synonym (同义词)', value: 'search.synonym' }
              ]" />
              <n-button size="small" secondary :loading="loading" @click="loadRules">刷新</n-button>
              <n-button size="small" secondary @click="exportRules">导出 JSON</n-button>
            </n-space>

            <n-card size="small" title="沙箱试跑（零落盘即时验证）">
              <n-space vertical :size="8">
                <n-space :size="8">
                  <n-select v-model:value="testKind" size="small" style="width: 120px" :options="[
                    { label: '正则 (regex)', value: 'regex' },
                    { label: '词表 (wordlist)', value: 'wordlist' }
                  ]" />
                  <n-input v-model:value="testPayload" placeholder="输入正则或逗号分隔词表" size="small" style="flex: 1; min-width: 180px; max-width: 100%" />
                </n-space>
                <n-input v-model:value="testSample" type="textarea" :autosize="{ minRows: 2, maxRows: 3 }" placeholder="样本文本" size="small" />
                <n-button size="small" type="primary" secondary @click="runSandboxTest">试跑匹配</n-button>
                <n-alert v-if="testResult" :type="(testResult.Ok ?? testResult.ok) ? 'success' : 'error'" size="small" :title="(testResult.Ok ?? testResult.ok) ? ('命中 ' + (testResult.MatchCount ?? testResult.matchCount) + ' 处') : (testResult.Error ?? testResult.error)">
                  <div v-if="(testResult.SampleMatches ?? testResult.sampleMatches)?.length" style="font-size: 12px">{{ (testResult.SampleMatches ?? testResult.sampleMatches).join(' | ') }}</div>
                </n-alert>
              </n-space>
            </n-card>

            <n-card size="small" :title="'已生效规则 (' + rules.length + ')'">
              <n-space vertical :size="8">
                <div v-for="r in rules" :key="(r.Namespace || r.namespace) + ':' + (r.RuleId || r.ruleId)" style="padding: 8px; border-radius: 6px; background: rgba(128,128,128,0.08); font-size: 12px">
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                    <strong>{{ r.DisplayName || r.displayName }}</strong>
                    <n-tag size="tiny" type="info">{{ r.Namespace || r.namespace }} / {{ r.RuleId || r.ruleId }}</n-tag>
                  </div>
                  <div style="opacity: 0.75; font-family: monospace; word-break: break-all">{{ r.Payload || r.payload }}</div>
                </div>
              </n-space>
            </n-card>
          </n-space>
        </n-drawer-content>
      </n-drawer>
    `
});

export default RulesCenterDrawer;
