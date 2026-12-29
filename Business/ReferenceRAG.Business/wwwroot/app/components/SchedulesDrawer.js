import Panel from './SchedulesPanel.js';

export default {
    name: 'SchedulesDrawer',
    components: { Panel },
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] }
    },
    emits: ['update:show'],
    template: `
      <n-drawer display-directive="show" :show="show" @update:show="$emit('update:show', $event)" width="min(580px, 100vw)" placement="right">
        <n-drawer-content title="定时任务与增量整理调度" closable>
          <Panel v-bind="$props" />
        </n-drawer-content>
      </n-drawer>`
};
