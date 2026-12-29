import Panel from './ScopedAnalysisPanel.js';

export default {
    name: 'ScopedAnalysisDrawer',
    components: { Panel },
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] },
        defaultKbId: { type: String, default: '' }
    },
    emits: ['update:show'],
    template: `
      <n-drawer display-directive="show" :show="show" @update:show="$emit('update:show', $event)" width="min(560px, 100vw)" placement="right">
        <n-drawer-content title="范围限定 AI 分层分析 (Map-Reduce)" closable>
          <Panel v-bind="$props" />
        </n-drawer-content>
      </n-drawer>`
};
