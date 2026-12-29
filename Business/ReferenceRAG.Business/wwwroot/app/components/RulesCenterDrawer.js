import Panel from './RulesCenterPanel.js';

export default {
    name: 'RulesCenterDrawer',
    components: { Panel },
    props: {
        show: { type: Boolean, default: false }
    },
    emits: ['update:show'],
    template: `
      <n-drawer display-directive="show" :show="show" @update:show="$emit('update:show', $event)" width="min(600px, 100vw)" placement="right">
        <n-drawer-content title="动态规则与字典中心" closable>
          <Panel v-bind="$props" />
        </n-drawer-content>
      </n-drawer>`
};
