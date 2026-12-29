import { createRouter, createWebHistory, createWebHashHistory } from 'vue-router';
import {ragFetch as fetch, isDesktop} from '/core/transport/index.js';
import { API_URL, APP_BASE_PATH } from '/app/config/env.js';
import { useAuthStore } from '/app/stores/auth.js';
const routes = [
    {
        path: '/login',
        name: 'Login',
        component: () => import('/app/views/Login.js'),
        meta: { title: '登录', public: true }
    },
    {
        path: '/',
        name: 'Layout',
        component: () => import('/app/layouts/MainLayout.js'),
        redirect: '/dashboard',
        children: [
            {
                path: 'dashboard',
                name: 'Dashboard',
                component: () => import('/app/views/Dashboard.js'),
                meta: { title: 'Dashboard' }
            },
            {
                path: 'search',
                name: 'Search',
                component: () => import('/app/views/Search.js'),
                meta: { title: '向量搜索' }
            },
            {
                path: 'file-search',
                name: 'FileSearch',
                component: () => import('/app/views/FileSearch.js'),
                meta: { title: '文本搜索' }
            },
            {
                path: 'reader',
                name: 'Reader',
                component: () => import('/app/views/Reader.js'),
                meta: { title: '文本阅读' }
            },
            {
                path: 'knowledge-bases',
                name: 'KnowledgeBases',
                component: () => import('/app/views/KnowledgeBases.js'),
                meta: { title: '知识库管理' }
            },
            {
                path: 'bookshelves',
                name: 'Bookshelves',
                component: () => import('/app/views/Bookshelves.js'),
                meta: { title: '快速书架' }
            },
            {
                path: 'sources',
                name: 'Sources',
                component: () => import('/app/views/Sources.js'),
                meta: { title: '源管理' }
            },
            {
                path: 'settings',
                name: 'Settings',
                component: () => import('/app/views/Settings.js'),
                meta: { title: '设置' }
            },
            {
                path: 'performance',
                name: 'Performance',
                component: () => import('/app/views/Performance.js'),
                meta: { title: '性能测试' }
            },
            {
                path: 'api-help',
                name: 'ApiHelp',
                component: () => import('/app/views/ApiHelp.js'),
                meta: { title: 'API 文档' }
            },
            {
                path: 'logs',
                name: 'Logs',
                component: () => import('/app/views/Logs.js'),
                meta: { title: '日志查看' }
            },
            {
                path: 'models',
                name: 'Models',
                component: () => import('/app/views/Models.js'),
                meta: { title: '模型管理' }
            },
            {
                path: 'system',
                name: 'System',
                component: () => import('/app/views/System.js'),
                meta: { title: '系统监控' }
            },
            {
                path: 'bm25-index',
                name: 'BM25Index',
                component: () => import('/app/views/BM25Index.js'),
                meta: { title: 'BM25索引' }
            },
            {
                path: 'guide',
                name: 'Guide',
                component: () => import('/app/views/Guide.js'),
                meta: { title: '使用指南' }
            },
            {
                path: 'graph',
                name: 'Graph',
                component: () => import('/app/views/Graph.js'),
                meta: { title: '知识图谱' }
            },
            {
                path: 'ner-curation',
                name: 'NerCuration',
                component: () => import('/app/views/NerCuration.js'),
                meta: { title: '词法与 NER 治理' }
            },
            {
                path: 'chat',
                name: 'Chat',
                component: () => import('/app/views/Chat.js'),
                meta: { title: 'AI 对话' }
            },
            {
                path: 'apikeys',
                alias: '/api-keys',
                name: 'ApiKeys',
                component: () => import('/app/views/ApiKeys.js'),
                meta: { title: 'API 授权' }
            }
        ]
    }
];
const router = createRouter({
    history: isDesktop ? createWebHashHistory() : createWebHistory(APP_BASE_PATH ? `${APP_BASE_PATH}/` : '/'),
    routes
});
// 缓存服务端是否需要认证的状态
let serverAuthRequired = null;

router.beforeEach(async (to, _from, next) => {
    document.title = `${to.meta.title || 'ReferenceRAG'} - ReferenceRAG`;
    const authStore = useAuthStore();

    // 首次访问时检查服务端是否启用了 API Key 认证
    if (serverAuthRequired === null) {
        try {
            serverAuthRequired = await authStore.checkAuthRequired();
        } catch {
            serverAuthRequired = false;
        }
    }

    // 服务端未启用认证时，所有路由皆可自由访问
    if (!serverAuthRequired) {
        return next();
    }

    // 公开路由直接放行
    if (to.meta.public) {
        // 已登录用户访问登录页时重定向到首页
        if (authStore.isAuthenticated) {
            return next({ path: '/' });
        }
        return next();
    }

    // 需要认证的路由检查登录状态
    if (!authStore.isAuthenticated) {
        return next({
            path: '/login',
            query: { redirect: to.fullPath }
        });
    }

    next();
});

export default router;
