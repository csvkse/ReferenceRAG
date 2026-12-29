import { routes as destinations } from '../navigation/registry.js';
import { createRouter, createWebHistory, createWebHashHistory } from 'vue-router';
import {isDesktop} from '/core/transport/index.js';
import { APP_BASE_PATH } from '/app/config/env.js';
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
        children: destinations
    }
];
const router = createRouter({
    history: isDesktop ? createWebHashHistory() : createWebHistory(APP_BASE_PATH ? `${APP_BASE_PATH}/` : '/'),
    routes
});
// 缓存服务端是否需要认证的状态


router.beforeEach(async (to, _from, next) => {
    const authStore = useAuthStore();

    // 首次访问时检查服务端是否启用了 API Key 认证
    if (authStore.required === null) {
        try {
            authStore.required = await authStore.checkAuthRequired();
        } catch {
            authStore.required = true;
        }
    }

    if (!to.meta.public && authStore.authorized) await authStore.loadProfile();
    // 服务端未启用认证时，所有路由皆可自由访问
    if (!authStore.required) {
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

router.afterEach((to, from, failure) => {
    if (!failure) document.title = (to.meta.title || 'ReferenceRAG') + ' - ReferenceRAG';
});
export default router;
