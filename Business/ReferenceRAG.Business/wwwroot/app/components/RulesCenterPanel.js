import { debounceFilter } from '../services/workbenchRequests.js';
import { defineComponent, ref, watch } from 'vue';
import { useMessage } from 'naive-ui';
import { request as fetch, usePanel } from '../services/workbenchSession.js';
import { API_URL } from '/app/config/env.js';

const RulesCenterPanel = defineComponent({
    name: 'RulesCenterPanel',
    props: {
        show: { type: Boolean, default: false }
    },
    setup(props) {
        const message = useMessage();
        const loading = ref(false);
        const snapshotVersion = ref(0);
        const draft = ref(null);
        const saving = ref(false);
        const revisions = ref([]);
        const rules = ref([]);
        const filterNs = ref('');

        const testKind = ref('regex');
        const testPayload = ref('^\\s*(Chapter\\s+\\d+[^\\r\\n]{0,30})');
        const testSample = ref('Chapter 1: Intro\nHello world\nChapter 2: Deep Dive');
        const testResult = ref(null);

        let version = 0;
        const reset = () => {
            version++;
            loading.value = false;
            draft.value = null; revisions.value = [];
            rules.value = []; testResult.value = null; snapshotVersion.value = 0;
        };
        const { reader, observe } = usePanel(props, reset);
        const loadRules = async () => {
            const current = ++version;
            loading.value = true;
            const url = `${API_URL}/rules${filterNs.value ? '?ns=' + encodeURIComponent(filterNs.value) : ''}`;
            try {
                const data = await reader.read('list', url, async signal => (await fetch(url, { signal })).json());
                if (version !== current) return;
                snapshotVersion.value = data.snapshotVersion ?? data.SnapshotVersion ?? 0;
                rules.value = data.items ?? data.Items ?? [];
            } catch (e) {
                if (version === current && e.name !== 'AbortError') message.error('加载失败 · ' + e.message);
            } finally {
                if (version === current) loading.value = false;
            }
        };
        const filter = debounceFilter(loadRules);
        watch(filterNs, () => {
            reset();
            reader.clear();
            filter.queue();
        });
        observe(cleanup => {
            cleanup(() => { filter.cancel(); reset(); });
            loadRules();
        });

        let testVersion = 0;
        const runSandboxTest = async () => {
            const attempt = ++testVersion;
            const current = version;
            try {
                const res = await fetch(`${API_URL}/rules/test`, {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ ruleKind: testKind.value, payload: testPayload.value, sampleText: testSample.value })
                });
                const data = await res.json();
                if (current === version && attempt === testVersion) testResult.value = data;
            } catch (e) {
                message.error(`试跑失败: ${e.message}`);
            }
        };

        const exportRules = async () => {
            const current = version;
            try {
                const res = await fetch(`${API_URL}/rules/export`);
                const data = await res.json();
                if (current !== version) return;
                if (!navigator.clipboard) throw new Error('当前浏览器未提供剪贴板权限');
                await navigator.clipboard.writeText(JSON.stringify(data.rules || [], null, 2));
                message.success(`已导出 ${(data.rules || []).length} 条规则到剪贴板`);
            } catch (e) {
                message.error(`导出失败: ${e.message}`);
            }
        };

        function ruleUrl(rule) {
            return API_URL + '/rules/' + encodeURIComponent(rule.Namespace) + '/' + encodeURIComponent(rule.RuleId);
        }
        async function edit(rule) {
            draft.value = {...rule};
            testKind.value = rule.RuleKind;
            testPayload.value = rule.Payload;
            revisions.value = [];
            const url = ruleUrl(rule) + '/revisions';
            try {
                const data = await reader.read('revisions', url, async signal => (await fetch(url, {signal})).json());
                if (draft.value && ruleUrl(draft.value) + '/revisions' === url) revisions.value = data;
            } catch (e) { if (e.name !== 'AbortError') message.error(e.message); }
        }
        async function publish(revision) {
            if (saving.value || !draft.value || !window.confirm(revision ? '将历史内容发布为新版本？' : '发布当前规则？')) return;
            saving.value = true;
            const current = version;
            try {
                const rule = draft.value;
                const body = revision ? {...JSON.parse(revision.SnapshotJson), UpdatedAtUtcMs:rule.UpdatedAtUtcMs}
                    : {...rule, Payload:testPayload.value, RuleKind:testKind.value};
                await fetch(ruleUrl(rule), { method:'PUT',headers:{'Content-Type':'application/json'},body:JSON.stringify(body) });
                if (current === version) { draft.value = null; await loadRules(); }
            } catch (e) { message.error(e.status === 409 ? '已有更新，请重新载入规则' : e.message); }
            finally { saving.value = false; }
        }
        return {
            edit, publish, saving, draft, revisions,
            loading, snapshotVersion, rules, filterNs, testKind, testPayload, testSample, testResult,
            loadRules: filter.flush, runSandboxTest, exportRules
        };
    },
    template: `
          <n-space vertical :size="12">
            <n-text depth="3">规则快照 v{{ snapshotVersion }}</n-text>
            <n-space align="center" :size="8">
              <n-select v-model:value="filterNs" size="small" style="width: 210px" clearable placeholder="按命名空间过滤" :options="[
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

            <n-card v-if="draft" size="small" :title="draft.DisplayName">
              <n-space vertical>
                <n-text>在上方沙箱修改和测试内容后发布</n-text>
                <n-space><n-button :disabled="saving" @click="publish(null)">发布规则</n-button><n-button @click="draft=null">放弃</n-button></n-space>
                <n-button v-for="rev in revisions" :key="rev.RevisionId" :disabled="saving" @click="publish(rev)">恢复版本 {{ rev.RevisionId }}</n-button>
              </n-space>
            </n-card>
            <n-card size="small" :title="'已生效规则 (' + rules.length + ')'">
              <n-space vertical :size="8">
                <div v-for="r in rules" :key="(r.Namespace || r.namespace) + ':' + (r.RuleId || r.ruleId)" style="padding: 8px; border-radius: 6px; background: rgba(128,128,128,0.08); font-size: 12px">
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                    <strong>{{ r.DisplayName || r.displayName }}</strong>
                    <n-tag size="tiny" type="info">{{ r.Namespace || r.namespace }} / {{ r.RuleId || r.ruleId }}</n-tag>
                  </div>
                  <n-button v-if="!r.IsBuiltIn" text @click="edit(r)">编辑与历史</n-button>
                  <div style="opacity: 0.75; font-family: monospace; word-break: break-all">{{ r.Payload || r.payload }}</div>
                </div>
              </n-space>
            </n-card>
          </n-space>

    `
});

export default RulesCenterPanel;
