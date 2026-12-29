import Panel from './ExplorerWorkbenchPanel.js';

export default {
    name: 'ExplorerWorkbenchDrawer',
    components: { Panel },
    props: {
        show: { type: Boolean, default: false },
        kbOptions: { type: Array, default: () => [] },
        defaultKbId: { type: String, default: '' }
    },
    emits: ['update:show'],
    template: `
      <n-drawer display-directive="show" :show="show" @update:show="$emit('update:show', $event)" width="min(620px, 100vw)" placement="right">
        <n-drawer-content title="多维探索与项目树工作台 (0-Token)" closable>
          <Panel v-bind="$props" />
        </n-drawer-content>
      </n-drawer>`
};
