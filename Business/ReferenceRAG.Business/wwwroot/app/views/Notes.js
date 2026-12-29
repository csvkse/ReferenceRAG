import { ref } from 'vue';
import { useCenter } from '../services/center.js';
export default {
    name: 'Notes',
    setup() {
        const bases = ref([]);
        const kb = ref(null);
        const target = ref('');
        const editing = ref(null);
        function edit(row) {
            editing.value = row;
            if (row) { kb.value = row.KnowledgeBaseId; target.value = row.TargetId; }
            note.value = row?.Note || '';
            rating.value = row?.Rating || 0;
        }
        const note = ref('');
        const rating = ref(0);
        const rows = ref([]);
        const page = ref(1);
        const total = ref(0);
        function search(n = 1) {
            page.value = n;
            const q = new URLSearchParams({page:String(n),pageSize:'20'});
            if (kb.value) q.set('kbId',kb.value);
            if (target.value.trim()) q.set('targetId',target.value.trim());
            io.read('notes','/annotations?' + q, data => { rows.value = data.Items; total.value = data.TotalCount; });
        }
        function refresh() {
            io.read('bases','/knowledge-bases', list => { bases.value = list.map(k => ({value:k.Id,label:k.Name})); });
            search(page.value);
        }
        const io = useCenter(refresh, () => {
            rows.value = bases.value = []; kb.value = null; note.value = target.value = ''; total.value = 0; editing.value = null;
        });
        function save() {
            if (editing.value) {
                io.write('/annotations/' + editing.value.Id, 'PUT', {
                    note:note.value, rating:rating.value, expected:Date.parse(editing.value.UpdatedAtUtc)
                }, () => { edit(null); search(); });
                return;
            }
            io.write('/annotations','POST',{knowledgeBaseId:kb.value,targetId:target.value.trim(),anchorDomain:'file_text',
                granularity:'chapter',note:note.value,rating:rating.value}, () => { note.value = ''; search(); });
        }
        function archive(id) {
            if (window.confirm('确认归档这条笔记？')) io.write('/annotations/' + id,'DELETE',undefined, () => search());
        }
        return {...io,edit,editing,bases,kb,target,note,rating,rows,page,total,search,save,archive};
    },
    template: `
      <n-space vertical style="overflow-wrap:anywhere">
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-card title="评分与笔记" size="small"><n-space vertical>
          <n-select clearable :disabled="!!editing" v-model:value="kb" :options="bases" placeholder="知识库"/>
          <n-input :disabled="!!editing" v-model:value="target" placeholder="文档 ID"/>
          <n-input v-model:value="note" type="textarea" placeholder="笔记内容"/>
          <n-input-number v-model:value="rating" :min="-2" :max="2"><template #prefix>评分</template></n-input-number>
          <n-space><n-button @click="search()">查询笔记</n-button><n-button type="primary" :disabled="busy || !kb || !target.trim() || !note.trim()" @click="save">{{ editing ? '保存修改' : '新增笔记' }}</n-button><n-button v-if="editing" @click="edit(null)">取消编辑</n-button></n-space>
        </n-space></n-card>
        <n-card v-for="row in rows" :key="row.Id" size="small" :title="row.TargetId">
          <p>{{ row.Note }}</p><n-space>评分 {{ row.Rating }} · {{ row.Label }} <n-button v-if="!row.PromoteToSearch" @click="edit(row)">编辑</n-button><n-button :disabled="busy" @click="archive(row.Id)">归档</n-button></n-space>
        </n-card>
        <n-pagination :page="page" :page-size="20" :item-count="total" @update:page="search"/>
      </n-space>`
};
