export const groups = ['知识管理', '搜索与问答', '阅读与笔记', '知识分析', '工作流中心', '规则与治理', '系统与运维'];
export const pages = [
    { id: 'Dashboard', group: '顶部', title: '首页概览', path: 'dashboard', component: () => import('../views/Dashboard.js') },
    { id: 'KnowledgeBases', group: '知识管理', title: '知识库', path: 'knowledge-bases', component: () => import('../views/KnowledgeBases.js'), quick: true },
    { id: 'Sources', group: '知识管理', title: '数据源', path: 'sources', component: () => import('../views/Sources.js'), quick: true },
    { id: 'BM25Index', keywords: '全文 BM25', group: '知识管理', title: '索引管理', path: 'bm25-index', component: () => import('../views/BM25Index.js') },
    { id: 'Search', keywords: '向量 检索', group: '搜索与问答', title: '智能搜索', path: 'search', component: () => import('../views/Search.js'), quick: true },
    { id: 'FileSearch', group: '搜索与问答', title: '文本与代码搜索', path: 'file-search', component: () => import('../views/FileSearch.js') },
    { id: 'Chat', group: '搜索与问答', title: 'AI 对话', path: 'chat', component: () => import('../views/Chat.js'), quick: true },
    { id: 'Bookshelves', group: '阅读与笔记', title: '快速书架', path: 'bookshelves', component: () => import('../views/Bookshelves.js') },
    { id: 'Reader', group: '阅读与笔记', title: '文档阅读器', path: 'reader', component: () => import('../views/Reader.js') },
    { id: 'Notes', group: '阅读与笔记', title: '评分与笔记', path: 'notes', component: () => import('../views/Notes.js') },
    { id: 'Explore', group: '知识分析', title: '多维探索', path: 'analysis/explore', component: () => import('../views/Workbench.js'), load: () => import('../components/ExplorerWorkbenchPanel.js'), quick: true },
    { id: 'ScopedAnalysis', keywords: 'AI 分析', group: '知识分析', title: '范围分析', path: 'analysis/scoped', component: () => import('../views/Workbench.js'), load: () => import('../components/ScopedAnalysisPanel.js'), quick: true },
    { id: 'Graph', group: '知识分析', title: '知识图谱', path: 'graph', component: () => import('../views/Graph.js') },
    { id: 'Results', group: '知识分析', title: '分析成果', path: 'analysis/results', component: () => import('../views/RunCenter.js') },
    { id: 'Runs', group: '工作流中心', title: '运行管理', path: 'workflows/runs', component: () => import('../views/RunCenter.js') },
    { id: 'Definitions', group: '工作流中心', title: '工作流模板', path: 'workflows/definitions', component: () => import('../views/Definitions.js') },
    { id: 'Schedules', keywords: '计划 定时任务', group: '工作流中心', title: '定时调度', path: 'workflows/schedules', component: () => import('../views/Workbench.js'), load: () => import('../components/SchedulesPanel.js'), quick: true },
    { id: 'Policies', group: '工作流中心', title: '扫描策略', path: 'workflows/scan-policies', component: () => import('../views/Policies.js') },
    { id: 'Rules', keywords: '规则中心 字典', group: '规则与治理', title: '动态规则', path: 'governance/rules', component: () => import('../views/Workbench.js'), load: () => import('../components/RulesCenterPanel.js'), quick: true },
    { id: 'NerCuration', group: '规则与治理', title: '词法与实体治理', path: 'ner-curation', component: () => import('../views/NerCuration.js') },
    { id: 'Presets', group: '规则与治理', title: '分析预设', path: 'governance/presets', component: () => import('../views/Presets.js') },
    { id: 'Models', group: '系统与运维', title: '模型管理', path: 'models', component: () => import('../views/Models.js') },
    { id: 'System', group: '系统与运维', title: '系统监控', path: 'system', component: () => import('../views/System.js') },
    { id: 'Performance', group: '系统与运维', title: '性能与追踪', path: 'performance', component: () => import('../views/Performance.js') },
    { id: 'Logs', group: '系统与运维', title: '运行日志', path: 'logs', component: () => import('../views/Logs.js') },
    { id: 'ApiKeys', group: '系统与运维', title: 'API 授权', path: 'apikeys', component: () => import('../views/ApiKeys.js') },
    { id: 'Settings', group: '底部', title: '系统设置', path: 'settings', component: () => import('../views/Settings.js') },
    { id: 'ApiHelp', group: '底部', title: 'API 文档', path: 'api-help', component: () => import('../views/ApiHelp.js') },
    { id: 'Guide', group: '底部', title: '使用指南', path: 'guide', component: () => import('../views/Guide.js') }
];
export const routes = pages.map(({ id, path, title, group, component }) => ({
    name: id, path, component, meta: { title, group }
}));
const requirements = {
    Runs:'read', Definitions:'read', Results:'read', ScopedAnalysis:'read',
    Notes:'global', Policies:'global', Schedules:'global', Presets:'global', Rules:'global', Explore:'global'
};
export const allowed = (id, profile) => !requirements[id] || profile?.[requirements[id]] === true;
export const visiblePages = (authorized, profile) => authorized ? pages.filter(p => allowed(p.id, profile)) : [];
export const narrow = (width, mobile) => width < (mobile ? 800 : 768);
export const tools = pages.filter(page => page.load);
export const resolveTool = id => tools.find(page => page.id === id);
