import { ref } from 'vue';
import { useCenter, segment } from '../services/center.js';
export default {
    name: 'Policies',
    setup() {
        const bases = ref([]);
        const connectors = ref([]);
        const kb = ref(null);
        const connector = ref(null);
        const policy = ref(null);
        const modes = ['Manual','Scheduled','AutoWatch','Hybrid'].map((value,i) => ({value,label:['手动','定时','监听','混合'][i]}));
        const base = () => '/knowledge-bases/' + segment(kb.value) + '/connectors';
        const path = () => base() + '/' + segment(connector.value) + '/scan-policy';
        function choose(id) {
            kb.value = id;
            connector.value = policy.value = null;
            connectors.value = [];
            io.read('connectors', base(), rows => {
                if (kb.value === id) connectors.value = rows.map(c => ({value:c.Id,label:c.Kind + ' · ' + c.TargetPath}));
            });
        }
        function inspect(id) {
            connector.value = id;
            policy.value = null;
            const key = path();
            io.read('policy', key, data => { if (path() === key) policy.value = data; });
        }
        function refresh() {
            io.read('bases','/knowledge-bases', rows => { bases.value = rows.map(k => ({label:k.Name,value:k.Id})); });
            if (connector.value) inspect(connector.value);
        }
        function clear() { bases.value = connectors.value = []; kb.value = connector.value = policy.value = null; }
        const io = useCenter(refresh,clear);
        function save() {
            io.write(path(),'PUT',policy.value, data => { policy.value = data; });
        }
        return {...io,bases,connectors,kb,connector,policy,modes,choose,inspect,save};
    },
    template: `
      <n-card title="连接器扫描策略" size="small"><n-space vertical>
        <n-alert v-if="error" type="error">{{ error }}</n-alert>
        <n-select placeholder="选择知识库" :disabled="busy" :value="kb" :options="bases" @update:value="choose"/>
        <n-select placeholder="选择连接器" :disabled="busy" :value="connector" :options="connectors" @update:value="inspect"/>
        <template v-if="policy">
          <n-select v-model:value="policy.mode" :options="modes"/>
          <template v-if="['Scheduled','Hybrid'].includes(policy.mode)">
            <n-input v-model:value="policy.cronExpr" placeholder="Cron 表达式，留空按间隔触发"/>
            <n-input-number v-model:value="policy.intervalMinutes" :min="1" :max="10080"><template #prefix>间隔（分钟）</template></n-input-number>
          </template>
          <template v-if="['AutoWatch','Hybrid'].includes(policy.mode)">
            <n-input-number v-model:value="policy.debounceMs" :min="500" :max="60000"><template #prefix>合并窗口（毫秒）</template></n-input-number>
            <n-input-number v-model:value="policy.cooldownSeconds" :min="5" :max="3600"><template #prefix>冷却时间（秒）</template></n-input-number>
          </template>
          <n-text v-if="policy.boundScheduleId">绑定计划 {{ policy.boundScheduleId }}</n-text>
          <n-button type="primary" :loading="busy" @click="save">保存并应用策略</n-button>
        </template>
      </n-space></n-card>`
};
