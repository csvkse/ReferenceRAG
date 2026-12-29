import { ref } from 'vue';
import { useRouter } from 'vue-router';
import { kinds, title, useCenter, commandId } from '../services/center.js';

export default {
    name: 'Definitions',
    setup() {
        const router = useRouter();
        const rows = ref([]);
        const empty = () => ({name:'', workflowType:'kb_sync', version:0, maxTotalTokens:50000, text:'{}'});
        const draft = ref(empty());
        const preview = ref(null);
        function clear() { rows.value = []; draft.value = empty(); preview.value = null; }
        function refresh() { io.read('definitions','/workflows/definitions', list => { rows.value = list; }); }
        const io = useCenter(refresh, clear);
        function edit(row) {
            draft.value = row ? {...row,text:JSON.stringify(row.payload,null,2)} : empty();
            preview.value = null;
        }
        function save(published) {
            const {name,workflowType,maxTotalTokens,version,text} = draft.value;
            let payload;
            try { payload = JSON.parse(text); } catch { io.error.value = '参数必须是合法 JSON'; return; }
            if (!name.trim() || !payload?.knowledgeBaseId) { io.error.value = '请填写名称及 knowledgeBaseId'; return; }
            io.write('/workflows/definitions','POST',{name,workflowType,maxTotalTokens,version,payload,published}, () => { edit(); refresh(); });
        }
        function launch(row, dryRun) {
            if (!dryRun && !window.confirm('确认以该版本参数启动运行？可能产生模型费用。')) return;
            io.write('/workflows','POST',{workflowType:row.workflowType,payload:row.payload,maxTotalTokens:row.maxTotalTokens,dryRun,commandId:commandId()},
                data => { if (dryRun) preview.value = data; else router.push({name:'Runs',query:{run:data.runId}}); });
        }
        return { ...io, rows, draft, kinds, edit, save, launch, title, preview };
    },
    template: `
      <n-space vertical>
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-card title="工作流模板" size="small"><n-space vertical>
          <n-input v-model:value="draft.name" placeholder="模板名称" :disabled="draft.version > 0"/>
          <n-select v-model:value="draft.workflowType" :options="kinds"/>
          <n-input-number v-model:value="draft.maxTotalTokens" :min="1"><template #prefix>Token 上限</template></n-input-number>
          <n-text>JSON 参数需包含 knowledgeBaseId。实体普查、领域分析和跨文档联动还需 documentId。</n-text>
          <n-input type="textarea" :rows="5" v-model:value="draft.text" aria-label="模板参数"/>
          <n-space><n-button @click="edit()">新建</n-button><n-button :disabled="busy" @click="save(false)">保存草稿</n-button>
          <n-button type="primary" :disabled="busy" @click="save(true)">发布新版本</n-button></n-space>
          <n-alert v-if="preview">预估 {{ preview.totalUnits }} 步 · {{ preview.estimatedTokens }} Token</n-alert>
        </n-space></n-card>
        <n-card v-for="row in rows" :key="row.name + '/' + row.version" size="small" :title="row.name">
          <n-space>v{{ row.version }} · {{ title(row.workflowType) }} · {{ row.published ? '已发布' : '草稿' }}
            <n-button @click="edit(row)">编辑</n-button><n-button :disabled="busy" @click="launch(row,true)">预估</n-button>
            <n-button v-if="row.published" :disabled="busy" @click="launch(row,false)">启动运行</n-button>
          </n-space>
        </n-card>
      </n-space>`
};
