import { ref } from 'vue';
import { useCenter, segment } from '../services/center.js';
export default {
    name: 'Presets',
    setup() {
        const rows = ref([]);
        const blank = () => ({PresetId:'', DisplayName:'', Pattern:'', Enabled:true, Category:'general'});
        const draft = ref(blank());
        function refresh() { io.read('presets','/census-presets', data => { rows.value = data; }); }
        const io = useCenter(refresh, () => { rows.value = []; draft.value = blank(); });
        function edit(row) { draft.value = row ? {...row} : blank(); }
        function save() { io.write('/census-presets','POST',draft.value, () => { edit(); refresh(); }); }
        function remove(row) {
            if (window.confirm('确认删除该自定义预设？')) io.write('/census-presets/' + segment(row.PresetId),'DELETE');
        }
        return {...io,rows,draft,edit,save,remove};
    },
    template: `
      <n-space vertical>
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-card title="自定义普查预设" size="small"><n-space vertical>
          <n-input v-model:value="draft.PresetId" placeholder="预设 ID"/>
          <n-input v-model:value="draft.DisplayName" placeholder="名称"/>
          <n-input v-model:value="draft.Pattern" placeholder="匹配表达式"/>
          <n-space><n-button @click="edit()">清空</n-button><n-button type="primary" :disabled="busy || !draft.PresetId || !draft.DisplayName || !draft.Pattern" @click="save">保存预设</n-button></n-space>
        </n-space></n-card>
        <n-list><n-list-item v-for="row in rows" :key="row.PresetId">
          <n-space>{{ row.DisplayName }} · {{ row.PresetId }} <n-tag v-if="row.IsBuiltIn">内置</n-tag>
            <template v-else><n-button @click="edit(row)">编辑</n-button><n-button :disabled="busy" @click="remove(row)">删除</n-button></template>
          </n-space>
        </n-list-item></n-list>
      </n-space>`
};
