import { APP_BASE_PATH } from '../config/env.js';
import { groups, visiblePages, narrow } from '../navigation/registry.js';
import { defineComponent as _defineComponent } from 'vue';
import { ref, computed, h, inject, onMounted, onUnmounted, watch } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import { NIcon } from 'naive-ui';
import { BookOutline, MoonOutline, SunnyOutline, LogOutOutline, HomeOutline, SearchOutline, FolderOutline, SettingsOutline, SpeedometerOutline, CodeSlashOutline, CubeOutline, PulseOutline, HelpCircleOutline, LayersOutline, ConstructOutline, TerminalOutline, InformationCircleOutline, GitNetworkOutline, ChatbubblesOutline, DocumentTextOutline, KeyOutline, MenuOutline, LibraryOutline, ServerOutline, ListOutline, ReaderOutline, CreateOutline, CompassOutline, AnalyticsOutline, TrophyOutline, PlayCircleOutline, GitBranchOutline, TimeOutline, ScanOutline, ShieldCheckmarkOutline, PricetagsOutline, OptionsOutline, HardwareChipOutline, StatsChartOutline } from '@vicons/ionicons5';
import { useIndexStore } from '/app/stores/index.js';
import { useAuthStore } from '/app/stores/auth.js';
import { useBreakpoints } from '/core/responsive.js';
const component = /*@__PURE__*/ _defineComponent({
    __name: 'MainLayout',
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const route = useRoute();
        const indexStore = useIndexStore();
        onMounted(() => indexStore.connect());
        onUnmounted(() => indexStore.disconnect());
        const authStore = useAuthStore();
        const { isTablet } = useBreakpoints();
        const isMobile = ref(narrow(window.innerWidth, false));
        const collapsed = ref(isTablet.value);
        const trigger = ref(null);
        const dialog = ref(null);
        let frame;
        function resize() {
            cancelAnimationFrame(frame);
            frame = requestAnimationFrame(() => {
                isMobile.value = narrow(window.innerWidth, isMobile.value);
            });
        }
        watch([isTablet, isMobile], () => { collapsed.value = isTablet.value; });
        function closeDrawer() {
            if (isMobile.value && !collapsed.value) {
                collapsed.value = true;
                trigger.value?.$el?.focus();
            }
        }
        const toggleSider = () => { collapsed.value = !collapsed.value; };
        // 获取主题上下文
        const themeContext = inject('themeContext');
        const connectionStatus = computed(() => indexStore.isConnected ? 'connected' : 'disconnected');
        const currentKey = computed(() => route.name);
        const currentTitle = computed(() => route.meta.title);
        const currentGroup = computed(() => groups.includes(route.meta.group) ? route.meta.group : '');
        const expanded = ref([]);
        const expand = keys => { expanded.value = keys; };
        const expandedKeys = computed(() => [...new Set([...expanded.value, currentGroup.value].filter(Boolean))]);
        const icons = [FolderOutline, SearchOutline, BookOutline, GitNetworkOutline, LayersOutline, ConstructOutline, PulseOutline];
        const renderIcon = icon => () => h(NIcon, null, { default: () => h(icon) });
        const pages = computed(() => visiblePages(authStore.authorized, authStore.profile));
        const accessible = computed(() => pages.value.some(p => p.id === currentKey.value));
        const itemIcons = {
            Dashboard: HomeOutline,
            KnowledgeBases: LibraryOutline,
            Sources: ServerOutline,
            BM25Index: ListOutline,
            Search: SearchOutline,
            FileSearch: CodeSlashOutline,
            Chat: ChatbubblesOutline,
            Bookshelves: BookOutline,
            Reader: ReaderOutline,
            Notes: CreateOutline,
            Explore: CompassOutline,
            ScopedAnalysis: AnalyticsOutline,
            Graph: GitNetworkOutline,
            Results: TrophyOutline,
            Runs: PlayCircleOutline,
            Definitions: GitBranchOutline,
            Schedules: TimeOutline,
            Policies: ScanOutline,
            Rules: ShieldCheckmarkOutline,
            NerCuration: PricetagsOutline,
            Presets: OptionsOutline,
            Models: CubeOutline,
            System: HardwareChipOutline,
            Performance: SpeedometerOutline,
            Logs: TerminalOutline,
            ApiKeys: KeyOutline,
            Settings: SettingsOutline,
            ApiHelp: InformationCircleOutline,
            Guide: HelpCircleOutline,
        };
        const section = group => pages.value.filter(p => p.group === group).map(p => ({
            key: p.id, label: p.title,
            icon: renderIcon(itemIcons[p.id] || DocumentTextOutline)
        }));
        const top = computed(() => section('顶部'));
        const bottom = computed(() => section('底部'));
        const menuOptions = computed(() => groups.map((group, i) => ({
            key: group, label: group, icon: renderIcon(icons[i]), children: section(group)
        })).filter(item => item.children.length));
        const label = option => h('span', {
            'aria-current': option.key === currentKey.value ? 'page' : undefined,
            style: option.key === currentKey.value ? 'font-weight:600' : ''
        }, option.label);
        const retry = ref('');
        let generation = 0;
        async function handleMenuSelect(key) {
            if (!pages.value.some(p => p.id === key)) return;
            const ticket = ++generation;
            retry.value = '';
            try {
                if (key !== currentKey.value && await router.push({ name: key })) return;
                if (ticket === generation) {
                    dialog.value?.close();
                    closeDrawer();
                }
            } catch {
                if (ticket === generation) retry.value = key;
            }
        }
        const query = ref('');
        const recent = ref([]);
        const pins = ref([]);
        const storageKey = computed(() => {
            const id = authStore.profile?.id;
            return id && id !== 'anonymous_open_access' ? 'rr.nav.' + APP_BASE_PATH + '.' + id : null;
        });
        watch(storageKey, key => {
            pins.value = [];
            recent.value = [];
            if (!key) return;
            try {
                const saved = JSON.parse(localStorage.getItem(key) || '{}');
                const valid = id => pages.value.some(p => p.id === id);
                pins.value = (saved.pins || []).filter(valid);
                recent.value = (saved.recent || []).filter(valid).slice(0,6);
            } catch { /* Browser storage may be disabled. */ }
        }, {immediate:true});
        watch([pins, recent], () => {
            if (!storageKey.value) return;
            try { localStorage.setItem(storageKey.value, JSON.stringify({pins:pins.value,recent:recent.value})); }
            catch { /* Session-only preferences. */ }
        });
        watch(currentKey, id => {
            if (!pages.value.some(page => page.id === id)) return;
            retry.value = '';
            recent.value = [id, ...recent.value.filter(x => x !== id)].slice(0, 6);
        }, { immediate: true });
        watch(() => authStore.apiKey, () => {
            pins.value = [];
            recent.value = [];
            dialog.value?.close();
        });
        function pin(id) {
            pins.value = pins.value.includes(id) ? pins.value.filter(x => x !== id) : [...pins.value, id];
        }
        const matches = computed(() => {
            const order = [...pins.value, ...recent.value];
            const rank = p => order.includes(p.id) ? order.indexOf(p.id) : order.length;
            return pages.value.filter(p => [p.title, p.group, p.path, p.keywords].join(' ').toLowerCase()
                .includes(query.value.trim().toLowerCase())).sort((a,b) => rank(a) - rank(b));
        });
        function showSearch() {
            query.value = '';
            dialog.value.showModal();
            dialog.value.querySelector('input').focus();
        }
        function keys(event) {
            if (event.target.closest?.('.n-base-selection, .n-popover') || document.querySelector('.n-base-select-menu, .n-popover')) return;
            if (event.defaultPrevented || event.isComposing || document.querySelector('.n-modal, .n-drawer, dialog[open]')) return;
            if (event.key === 'Escape') closeDrawer();
            if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k' &&
                !event.target.closest('input,textarea,select,[contenteditable],.monaco-editor,.cm-editor')) {
                event.preventDefault();
                showSearch();
            }
        }
        function move(event) {
            if (event.isComposing) return;
            const items = [...dialog.value.querySelectorAll('[data-destination]')];
            if (!items.length) return;
            const index = items.indexOf(event.target);
            if (event.key === 'Enter' && event.target.tagName === 'INPUT') items[0].click();
            if (['ArrowDown','ArrowUp'].includes(event.key)) {
                event.preventDefault();
                items[(index + (event.key === 'ArrowDown' ? 1 : index < 0 ? 0 : -1) + items.length) % items.length].focus();
            }
        }
        onMounted(() => {
            window.addEventListener('resize', resize);
            window.addEventListener('keydown', keys);
        });
        onUnmounted(() => {
            cancelAnimationFrame(frame);
            window.removeEventListener('resize', resize);
            window.removeEventListener('keydown', keys);
        });
        const toggleTheme = () => {
            themeContext?.toggleTheme();
        };
        const handleLogout = () => {
            authStore.logout();
            router.push('/login');
        };
        const goHome = () => {
            router.push({ name: 'Dashboard' });
        };
        const __returned__ = { accessible, top, bottom, label, expand, expandedKeys, currentGroup, retry, trigger, dialog, query, matches, pins, recent, pin, showSearch, move, closeDrawer, router, route, indexStore, authStore, isMobile, isTablet, collapsed, toggleSider, themeContext, connectionStatus, currentKey, currentTitle, renderIcon, menuOptions, handleMenuSelect, toggleTheme, handleLogout, goHome, get NIcon() { return NIcon; }, get BookOutline() { return BookOutline; }, SearchOutline, get MenuOutline() { return MenuOutline; }, get MoonOutline() { return MoonOutline; }, get SunnyOutline() { return SunnyOutline; }, get LogOutOutline() { return LogOutOutline; } };
        return __returned__;
    }
});

component.template = `
  <n-layout has-sider class="app-shell">
    <n-layout-sider
      bordered
      :class="{ 'app-sider--mobile': isMobile }"
      :position="isMobile ? 'absolute' : 'static'"
      :collapse-mode="isMobile ? 'transform' : 'width'"
      :collapsed-width="isMobile ? 0 : 64"
      :width="240"
      :collapsed="collapsed"
      :show-trigger="!isMobile"
      @collapse="collapsed = true"
      @expand="collapsed = false"
    >
      <div style="display:flex;flex-direction:column;height:100%;min-height:0">
      <div class="logo">
        <n-icon size="28" color="#63e2b7">
          <BookOutline />
        </n-icon>
        <span v-show="!collapsed" class="logo-text">ReferenceRAG</span>
      </div>
      <n-menu v-for="part in ['top','middle','bottom']" :key="part"
        :style="part === 'middle' ? 'flex:1;min-height:0;overflow:auto' : 'flex:none'"
        :collapsed="collapsed" :collapsed-width="isMobile ? 0 : 64" :collapsed-icon-size="22"
        :options="part === 'top' ? top : part === 'bottom' ? bottom : menuOptions"
        :expanded-keys="expandedKeys" @update:expanded-keys="expand"
        :render-label="label" :value="currentKey" @update:value="handleMenuSelect" />
      </div>
    </n-layout-sider>
    <div v-if="isMobile && !collapsed" class="sider-mask" @click="closeDrawer"></div>
    <n-layout>
      <n-layout-header bordered class="app-header" :style="{ padding: isMobile ? '0 12px' : '0 20px' }">
        <div class="header-left">
          <n-button v-if="isMobile" text ref="trigger" class="mobile-menu-btn" aria-label="切换导航菜单" @click="toggleSider">
            <template #icon>
              <n-icon size="24"><MenuOutline /></n-icon>
            </template>
          </n-button>
          <div class="header-breadcrumb">
            <n-breadcrumb>
              <n-breadcrumb-item @click="goHome" style="cursor: pointer">ReferenceRAG</n-breadcrumb-item>
              <n-breadcrumb-item v-if="currentGroup && !isTablet">{{ currentGroup }}</n-breadcrumb-item><n-breadcrumb-item>{{ currentTitle }}</n-breadcrumb-item>
            </n-breadcrumb>
          </div>
        </div>
        <n-space align="center" :wrap="false" class="header-actions">
          <n-button text aria-label="搜索菜单" title="搜索菜单 Ctrl+K" @click="showSearch"><n-icon><SearchOutline /></n-icon></n-button>
          <n-badge :dot="isMobile" :value="connectionStatus" :type="connectionStatus === 'connected' ? 'success' : 'error'" />
          <n-button text @click="toggleTheme">
            <template #icon>
              <n-icon>
                <MoonOutline v-if="!themeContext?.isDark.value" />
                <SunnyOutline v-else />
              </n-icon>
            </template>
          </n-button>
          <n-button v-if="authStore.isAuthenticated" text @click="handleLogout">
            <template #icon>
              <n-icon><LogOutOutline /></n-icon>
            </template>
          </n-button>
        </n-space>
      </n-layout-header>
      <n-layout-content class="app-content" :style="{ padding: isMobile ? '12px' : '20px' }">
        <dialog ref="dialog" aria-label="搜索菜单" @keydown="move" style="width:min(420px,80vw);max-height:65vh;border:0;border-radius:12px;background:var(--n-color,Canvas);color:inherit">
          <input v-model="query" aria-label="搜索页面" placeholder="搜索页面" style="box-sizing:border-box;width:100%;padding:10px">
          <div v-for="item in matches" :key="item.id" style="display:flex;align-items:center;gap:8px;margin-top:8px">
            <n-button data-destination style="flex:1" @click="handleMenuSelect(item.id)">{{ item.title }} {{ recent.includes(item.id) ? '· 最近' : '' }}</n-button>
            <n-button :aria-label="'收藏' + item.title" :aria-pressed="pins.includes(item.id)" @click="pin(item.id)">{{ pins.includes(item.id) ? '★' : '☆' }}</n-button>
          </div>
          <p v-if="!matches.length">没有匹配页面</p>
          <n-button @click="dialog.close()">关闭</n-button>
        </dialog>
        <n-alert v-if="retry" type="error">页面加载失败 <n-button @click="handleMenuSelect(retry)">重试</n-button></n-alert>
        <n-alert v-if="!accessible" type="warning">当前权限不足或授权服务不可用 <n-button @click="goHome">返回首页</n-button><n-button @click="authStore.loadProfile()">重新验证</n-button></n-alert>
        <router-view v-if="accessible" v-slot="{ Component, route }">
          <keep-alive :max="29">
            <component :is="Component" :key="route.name" />
          </keep-alive>
        </router-view>
      </n-layout-content>
    </n-layout>
  </n-layout>
`;
component.__scopeId = "data-v-74870106";
export default component;
