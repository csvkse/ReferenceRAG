import axios from 'axios';
import { API_URL } from '/app/config/env.js';
// PascalCase ↔ camelCase conversion utilities
// Backend uses PropertyNamingPolicy = null (PascalCase), frontend uses camelCase
const toCamel = (str) => str.charAt(0).toLowerCase() + str.slice(1);
const toPascal = (str) => str.charAt(0).toUpperCase() + str.slice(1);
function transformKeysDeep(obj, keyFn) {
    if (obj === null || obj === undefined)
        return obj;
    if (typeof obj === 'string' || typeof obj === 'number' || typeof obj === 'boolean')
        return obj;
    if (Array.isArray(obj))
        return obj.map((item) => transformKeysDeep(item, keyFn));
    if (obj instanceof Date)
        return obj;
    const result = {};
    for (const [k, v] of Object.entries(obj)) {
        result[keyFn(k)] = transformKeysDeep(v, keyFn);
    }
    return result;
}
const api = axios.create({
    baseURL: API_URL,
    timeout: 60000,
    headers: { 'Content-Type': 'application/json' }
});
// Transform outgoing request body: camelCase → PascalCase
api.interceptors.request.use((config) => {
    if (config.data instanceof FormData) {
        if (config.headers) {
            if (typeof config.headers.delete === 'function') config.headers.delete('Content-Type');
            delete config.headers['Content-Type'];
        }
        return config;
    }
    if (config.data && typeof config.data === 'object' && !(config.data instanceof Blob) && !(config.data instanceof ArrayBuffer)) {
        config.data = transformKeysDeep(config.data, toPascal);
    }
    return config;
});
// Transform incoming response data: PascalCase → camelCase
api.interceptors.response.use((response) => {
    if (response.data && typeof response.data === 'object') {
        response.data = transformKeysDeep(response.data, toCamel);
    }
    return response;
}, (error) => {
    if (axios.isCancel(error)) return Promise.reject(error);
    console.error('API Error:', error.response?.data || error.message);
    // 401 未授权，跳转登录页
    if (error.response?.status === 401) {
        // 清除本地存储的 API Key
        localStorage.removeItem('reference_rag_api_key');
        // 跳转登录页（避免重复跳转）
        if (window.location.pathname !== '/login') {
            window.location.href = window.location.protocol === 'app:' ? '/index.html#/login' : '/login';
        }
    }
    return Promise.reject(error);
});
// AI Query
export const aiQueryApi = {
    query: (data, config) => api.post('/ai/query', data, config),
    drilldown: (data) => api.post('/ai/drill-down', data)
};
// Dashboard API removed — use indexApi.getSummary() + sourcesApi.getAll()
// Sources
export const sourcesApi = {
    getAll: () => api.get('/Sources'),
    getByName: (name) => api.get(`/Sources/${encodeURIComponent(name)}`),
    create: (data) => api.post('/Sources', data),
    update: (name, data) => api.put(`/Sources/${encodeURIComponent(name)}`, data),
    delete: (name, deleteData = false, cascade = false) =>
        api.delete(`/Sources/${encodeURIComponent(name)}`, { params: { deleteData, cascade } }),
    toggle: (name, enabled) => api.patch(`/Sources/${encodeURIComponent(name)}/toggle`, { enabled }),
    startIndex: (name, force = false) => api.post(`/Sources/${encodeURIComponent(name)}/index`, { force }),
    scan: (name) => api.get(`/Sources/${encodeURIComponent(name)}/scan`),
    getFiles: (name) => api.get(`/Sources/${encodeURIComponent(name)}/files`),
    getFileLines: (data) => api.post('/Sources/file/lines', data),
    getFilesInfo: (data) => api.post('/Sources/files/info', data),
    link: (name, knowledgeBaseId) => api.post(`/Sources/${encodeURIComponent(name)}/link`, { knowledgeBaseId }),
    unlink: (name, knowledgeBaseId, reclaim = 'retain') =>
        api.delete(`/Sources/${encodeURIComponent(name)}/link`, { params: { knowledgeBaseId, reclaim } })
};
// Index Jobs — /api/index/jobs
export const indexJobsApi = {
    startJob: (request) => api.post('/index/jobs', request || {}),
    getActive: () => api.get('/index/jobs'),
    getAll: () => api.get('/index/jobs/all'),
    getHistory: () => api.get('/index/jobs/history'),
    clearHistory: () => api.delete('/index/jobs/history'),
    getJob: (jobId) => api.get(`/index/jobs/${encodeURIComponent(jobId)}`),
    cancelJob: (jobId) => api.post(`/index/jobs/${encodeURIComponent(jobId)}/cancel`)
};
// Index Management — /api/index
export const indexApi = {
    getSummary: () => api.get('/index/summary'),
    getModels: () => api.get('/index/models'),
    getCurrentModel: () => api.get('/index/models/current'),
    deleteModel: (modelName) => api.delete(`/index/models/${encodeURIComponent(modelName)}`),
    deleteAllModels: () => api.delete('/index/models'),
    deleteAllData: () => api.delete('/index/data'),
    rebuild: (request) => api.post('/index/rebuild', request || {}),
    rebuildSource: (sourceName) => api.post(`/index/rebuild/${encodeURIComponent(sourceName)}`),
    rechunk: (sources) => api.post('/index/rechunk', { sources }),
    rechunkSource: (sourceName) => api.post(`/index/rechunk/${encodeURIComponent(sourceName)}`),
    cleanup: () => api.post('/index/cleanup')
};
export const settingsApi = {
    get: () => api.get('/Settings'),
    save: (config) => api.post('/Settings', config),
    updateModelsPath: (modelsPath, migrateExisting = false) => api.patch('/Settings/models-path', { modelsPath, migrateExisting }),
    getCudaAvailability: () => api.get('/Settings/cuda-availability'),
    getHardwareAccelerationStatus: () => api.get('/Settings/hardware-acceleration/status'),
    verifyHfToken: (token, endpoint) => api.post('/Settings/verify-hf-token', { token, endpoint }),
    previewChatPerformance: (data) => api.post('/Settings/chat-performance/preview', data),
    testSystemOne: (data) => api.post('/Settings/test-systemone', data),
    testProxy: (data) => api.post('/Settings/test-proxy', data),
    testCognitiveBackend: (data) => api.post('/Settings/test-cognitive-backend', data),
    testNerHttp: (data) => api.post('/Settings/test-ner-http', data),
    getComponentConfig: (key) => api.get(`/Settings/components/${encodeURIComponent(key)}`),
    saveComponentConfig: (key, config) => api.put(`/Settings/components/${encodeURIComponent(key)}`, config),
    resetComponentConfig: (key) => api.delete(`/Settings/components/${encodeURIComponent(key)}`),
    listComponentConfigs: () => api.get('/Settings/components')
};
// OCR 多模态视觉感知与通用识别
export const ocrApi = {
    recognize: (data) => api.post('/ocr/recognize', data),
    recognizeMultipart: (formData) => api.post('/ocr/recognize', formData),
    recognizeBatch: (data) => api.post('/ocr/recognize/batch', data),
    createJob: (data) => api.post('/ocr/jobs', data),
    createJobMultipart: (formData) => api.post('/ocr/jobs', formData),
    getJob: (jobId) => api.get(`/ocr/jobs/${encodeURIComponent(jobId)}`),
    cancelJob: (jobId) => api.post(`/ocr/jobs/${encodeURIComponent(jobId)}/cancel`),
    getStatus: () => api.get('/ocr/status'),
    getCapabilities: () => api.get('/ocr/capabilities'),
    getProfiles: () => api.get('/ocr/profiles'),
    getProfile: (id) => api.get(`/ocr/profiles/${encodeURIComponent(id)}`),
    saveProfile: (profile) => api.put(`/ocr/profiles/${encodeURIComponent(profile.id)}`, {
        name: profile.name,
        description: profile.description,
        parameters: profile.parameters
    }),
    deleteProfile: (id) => api.delete(`/ocr/profiles/${encodeURIComponent(id)}`),
    getPackages: () => api.get('/ocr/packages'),
    downloadPackage: (packageId) => api.post(`/ocr/packages/${encodeURIComponent(packageId)}/download`),
    getPackageProgress: (packageId) => api.get(`/ocr/packages/${encodeURIComponent(packageId)}/progress`)
};
// Performance
export const performanceApi = {
    getModelStatus: () => api.get('/performance/model-status'),
    getRerankStatus: () => api.get('/performance/rerank-status'),
    benchmark: (data) => api.post('/Performance/benchmark', data || {}),
    quickTest: (textLength = 10000) => api.get(`/Performance/quick-test?textLength=${textLength}`),
    batchSizes: (data) => api.post('/Performance/batch-sizes', data || {}),
    memoryTest: (vectorCount = 1000, dimension = 512) => api.get(`/Performance/memory-test?vectorCount=${vectorCount}&dimension=${dimension}`),
    getSearchTrace: () => api.get('/performance/search-trace'),
    resetSearchTrace: () => api.delete('/performance/search-trace')
};
export const semanticTestApi = {
    shortText: (data) => api.post('/SemanticTest/short-text', data),
    longText: (data) => api.post('/SemanticTest/long-text', data),
    getRecords: () => api.get('/SemanticTest/records'),
    clearRecords: () => api.delete('/SemanticTest/records'),
    getPresets: () => api.get('/SemanticTest/presets'),
    runPreset: (suiteName) => api.post(`/SemanticTest/preset/${suiteName}`),
    getRetrievalPresets: () => api.get('/SemanticTest/retrieval-presets'),
    getRetrievalPreset: (suiteName) => api.get(`/SemanticTest/retrieval-preset/${suiteName}`),
    runRetrievalPreset: (suiteName) => api.post(`/SemanticTest/retrieval-preset/${suiteName}`),
    getStatistics: () => api.get('/SemanticTest/statistics'),
    modelProbe: () => api.get('/SemanticTest/model-probe')
};
// Models
export const modelsApi = {
    getAll: () => api.get('/Models'),
    getCurrent: () => api.get('/Models/current'),
    switch: (modelName, deleteOldVectors = false) => api.post(`/Models/switch`, { modelName, deleteOldVectors }),
    download: (modelName, onnxFilePath, format, repository) => api.post(`/Models/download/${modelName}`, { onnxFilePath, format, repository }),
    getDownloadProgress: (modelName) => api.get(`/Models/download/${modelName}/progress`),
    getActiveDownloads: () => api.get('/Models/downloads/active'),
    convert: (modelName, targetFormat) => api.post(`/Models/${modelName}/convert`, { targetFormat }),
    getConvertProgress: (modelName) => api.get(`/Models/${modelName}/convert/progress`),
    addCustom: (huggingFaceId, displayName) => api.post('/Models/custom', { huggingFaceId, displayName }),
    delete: (modelName) => api.delete(`/Models/${modelName}`),
    getSpecializedPackages: (capability) => api.get('/Models/specialized', { params: capability ? { capability } : {} }),
    downloadSpecializedPackage: (capability, packageId, payload) => api.post(`/Models/specialized/${encodeURIComponent(capability)}/${encodeURIComponent(packageId)}/download`, payload || {}),
    activateSpecializedPackage: (capability, packageId) => api.post(`/Models/specialized/${encodeURIComponent(capability)}/${encodeURIComponent(packageId)}/activate`),
    deactivateSpecializedPackage: (capability) => api.post(`/Models/specialized/${encodeURIComponent(capability)}/deactivate`),
    getDownloadOptions: (modelName, config) => api.get(`/Models/download-options/${modelName}`, config),
    // Rerank Models
    getRerankModels: () => api.get('/Models/rerank'),
    getDownloadedRerankModels: () => api.get('/Models/rerank/downloaded'),
    getCurrentRerankModel: () => api.get('/Models/rerank/current'),
    switchRerankModel: (modelName) => api.post(`/Models/rerank/switch`, { modelName }),
    downloadRerankModel: (modelName, onnxFilePath, format, repository) => api.post(`/Models/rerank/download/${modelName}`, { onnxFilePath, format, repository }),
    getRerankDownloadProgress: (modelName) => api.get(`/Models/rerank/download/${modelName}/progress`),
    deleteRerankModel: (modelName) => api.delete(`/Models/rerank/${modelName}`),
    getRerankDownloadOptions: (modelName, config) => api.get(`/Models/rerank/download-options/${modelName}`, config),
    // Chat Models
    getChatModels: () => api.get('/Models/chat'),
    getDownloadedChatModels: () => api.get('/Models/chat/downloaded'),
    getCurrentChatModel: () => api.get('/Models/chat/current'),
    switchChatModel: (modelName) => api.post('/Models/chat/switch', { modelName }),
    downloadChatModel: (modelName, onnxFilePath, format, repository) => api.post(`/Models/chat/download/${modelName}`, { onnxFilePath, format, repository }),
    getChatDownloadProgress: (modelName) => api.get(`/Models/chat/download/${modelName}/progress`),
    deleteChatModel: (modelName) => api.delete(`/Models/chat/${modelName}`),
    getChatDownloadOptions: (modelName, config) => api.get(`/Models/chat/download-options/${modelName}`, config),
    getChatProjectorStatus: (modelName, config) => api.get(`/Models/chat/${encodeURIComponent(modelName)}/projector/status`, config),
    downloadChatProjector: (modelName, projectorPath, repository) => api.post(`/Models/chat/${encodeURIComponent(modelName)}/projector/download`, { projectorPath, repository }),
    cancelDownload: (modelName) => api.delete(`/Models/download/${encodeURIComponent(modelName)}`),
    cancelRerankDownload: (modelName) => api.delete(`/Models/rerank/download/${encodeURIComponent(modelName)}`),
    cancelChatDownload: (modelName) => api.delete(`/Models/chat/download/${encodeURIComponent(modelName)}`),
    // 搜索开源社区模型变种与查看详情
    searchVariants: (query, format = null, limit = 15) => api.get('/Models/variants/search', { params: { query, format, limit } }),
    getVariantDetail: (repository) => api.get('/Models/variants/detail', { params: { repository } }),
    // 扫描模型目录
    scanModels: () => api.post('/Models/scan'),
    // 模型运行时状态
    getRuntimeStatus: () => api.get('/Models/runtime-status'),
    // 切换模型变体（嵌入、重排或聊天）
    switchVariant: (modelName, variantFileName, isRerank = false, modelType = null) => api.post('/Models/switch-variant', { modelName, variantFileName, isRerank, modelType }),
    // 删除模型特定变体
    deleteVariant: (modelName, variantFileName, isRerank = false) => api.delete(`/Models/variant?modelName=${encodeURIComponent(modelName)}&variantFileName=${encodeURIComponent(variantFileName)}&isRerank=${isRerank}`),
    // 动态拉取远程模型列表
    discoverRemoteModels: (data) => api.post('/Models/remote-models', data),
    // 探针测试并探测模型输出维度
    probeDimension: (data) => api.post('/Models/probe-dimension', data),
    // 模型启用/停用运营状态切换
    toggleEnabled: (modelName, enabled) => api.post(`/Models/${encodeURIComponent(modelName)}/toggle-enabled`, { enabled }),
    // 模型展示名（仅影响显示，不改变模型身份与索引）
    setDisplayName: (modelName, displayName, providerId = null) =>
        api.put(`/Models/${encodeURIComponent(modelName)}/display-name`, { displayName, providerId }),
    resetDisplayName: (modelName, providerId = null) =>
        api.delete(`/Models/${encodeURIComponent(modelName)}/display-name`, { params: providerId ? { providerId } : {} }),
    getDisplayNames: () => api.get('/Models/display-names'),
    // 集中式模型服务商管理 (Model Providers)
    getProviders: () => api.get('/Models/providers'),
    saveProvider: (data) => api.post('/Models/providers', data),
    deleteProvider: (id) => api.delete(`/Models/providers/${encodeURIComponent(id)}`),
    toggleProvider: (id) => api.post(`/Models/providers/${encodeURIComponent(id)}/toggle`),
    probeProviderModels: (id) => api.post(`/Models/providers/${encodeURIComponent(id)}/probe-models`),
    toggleProviderModel: (id, modelId, enabled) => api.post(`/Models/providers/${encodeURIComponent(id)}/toggle-model`, { modelId, enabled }),
    // 统一模型 URN Catalog 检索 (type = chat | embedding | rerank)
    getCatalog: (type) => api.get('/Models/catalog', { params: { type } }),
    getDownloaded: () => api.get('/Models/downloaded'),
    getRecommended: (language = null) => api.get('/Models/recommended', { params: language ? { language } : undefined })
};
// vectorsApi / vectorIndexApi removed — use indexJobsApi + indexApi
// System
export const systemApi = {
    getStatus: () => api.get('/system/status'),
    getHealth: () => api.get('/system/health'),
    getMetrics: () => api.get('/system/metrics'),
    getIndexMetrics: () => api.get('/system/metrics/index'),
    getMetricsSummary: () => api.get('/system/metrics/queries'),
    getRawMetrics: () => api.get('/system/metrics/raw'),
    getAlerts: () => api.get('/system/alerts'),
    checkAlerts: () => api.post('/system/alerts/check'),
    getAlertRules: () => api.get('/system/alerts/rules'),
    addAlertRule: (rule) => api.post('/system/alerts/rules', rule),
    deleteAlertRule: (ruleName) => api.delete(`/system/alerts/rules/${encodeURIComponent(ruleName)}`),
    restart: () => api.post('/system/restart')
};
// GPU 显存监控与释放
export const gpuApi = {
    getMemory: (deviceId = 0) => api.get('/gpu/memory', { params: { deviceId } }),
    getSessions: () => api.get('/gpu/sessions'),
    shrink: (name = null) => api.post('/gpu/shrink', null, { params: name ? { name } : undefined })
};
// 平台能力探测
export const platformApi = {
    getCapabilities: () => api.get('/platform/capabilities'),
    selectFolder: () => api.post('/platform/select-folder')
};
// OpenAI / Cohere / Jina 兼容端点探测
export const openAiCompatApi = {
    getModels: (includeAll = false) => api.get('/v1/models', { baseURL: '', params: includeAll ? { include_all: true } : undefined }),
    getModel: (modelId) => api.get(`/v1/models/${encodeURIComponent(modelId)}`, { baseURL: '' }),
    embeddings: (data) => api.post('/v1/embeddings', data, { baseURL: '' }),
    rerank: (data) => api.post('/v1/rerank', data, { baseURL: '' }),
    rerankSingle: (data) => api.post('/v1/rerank/single', data, { baseURL: '' })
};
// BM25 Index
export const bm25IndexApi = {
    // 索引操作
    indexAll: (kbId) => api.post('/bm25index/index', null, { params: { kbId } }),
    indexDocument: (chunkId, content) => api.post(`/bm25index/documents/${chunkId}`, { content }),
    clearIndex: (kbId) => api.delete('/bm25index/index', { params: { kbId } }),
    // 搜索
    search: (query, topK, kbId) => api.get('/bm25index/search', { params: { query, topK, kbId } }),
    // 统计
    getSummary: (kbId) => api.get('/bm25index/summary', { params: { kbId } })
};
// Rerank Test
export const rerankTestApi = {
    test: (data) => api.post('/RerankTest/test', data),
    getRecords: (params) => api.get('/RerankTest/records', { params }),
    getPresets: () => api.get('/RerankTest/presets'),
    runPreset: (suiteName) => api.post(`/RerankTest/preset/${suiteName}`),
    clearRecords: (params) => api.delete('/RerankTest/records', { params }),
    getStatistics: (params) => api.get('/RerankTest/statistics', { params }),
    benchmark: (data) => api.post('/RerankTest/benchmark', data)
};
// Paths
export const pathsApi = {
    getPaths: () => api.get('/paths')
};
// Knowledge Graph
export const graphApi = {
    stats: (kbId) => api.get('/graph/stats', { params: { kbId } }),
    node: (nodeId, kbId) => api.get('/graph/node', { params: { nodeId, kbId } }),
    neighbors: (nodeId, depth = 1, edgeTypes, kbId, signal) => api.get('/graph/neighbors', { params: { nodeId, depth, edgeTypes, kbId }, signal }),
    entitySummary: ({ nodeId, name, kbId, relatedLimit = 6, signal } = {}) =>
        api.get('/graph/entity-summary', { params: { nodeId, name, kbId, relatedLimit }, signal }),
    documentEntities: (path, kbId, limit = 80) => api.get('/graph/document-entities', { params: { path, kbId, limit } }),
    subgraph: (rootIds, depth = 1, kbId) => api.post('/graph/subgraph', { rootIds, depth }, { params: { kbId } }),
    view: (params, signal) => api.get('/graph/view', { params, signal }),
    explorerEntities: (params, signal) => api.get('/graph/explorer/entities', { params, signal }),
    explorerAppearances: (params, signal) => api.get('/graph/explorer/appearances', { params, signal }),
    explorerRelations: (params, signal) => api.get('/graph/explorer/relations', { params, signal }),
    rebuild: (kbId, force = false, strategy = 'auto', tier = 'auto') => api.post('/graph/rebuild', null, { params: { kbId, force, strategy, tier } }),
    benchmark: (payload) => api.post('/graph/benchmark', payload),
    rebuildStatus: () => api.get('/graph/rebuild/status'),
    createOrUpdateNode: (node, kbId) => api.post('/graph/nodes', node, { params: { kbId } }),
    deleteNode: (nodeId, kbId) => api.delete(`/graph/nodes/${encodeURIComponent(nodeId)}`, { params: { kbId } }),
    createEdge: (edge, kbId) => api.post('/graph/edges', edge, { params: { kbId } }),
    deleteEdge: (fromId, toId, type, kbId) => api.delete('/graph/edges', { params: { fromId, toId, type, kbId } })
};
// Lexical & NER Curation
export const nerCurationApi = {
    getGroups: () => api.get('/ner-curation/groups'),
    upsertGroup: (payload) => api.post('/ner-curation/groups', payload),
    deleteGroup: (id) => api.delete(`/ner-curation/groups/${encodeURIComponent(id)}`),
    getRules: (groupId) => api.get('/ner-curation/rules', { params: groupId ? { groupId } : {} }),
    upsertRulesBatch: (rules) => api.post('/ner-curation/rules/batch', { rules }),
    deleteRulesBatch: (ruleIds) => api.post('/ner-curation/rules/delete-batch', { ruleIds }),
    moveRulesGroup: (ruleIds, targetGroupId) => api.post('/ner-curation/rules/move-group', { ruleIds, targetGroupId }),
    replaceBindings: (groupId, bindings) => api.put(`/ner-curation/groups/${encodeURIComponent(groupId)}/bindings`, { bindings }),
    getProviders: () => api.get('/ner-curation/providers'),
    upsertChannelProvider: (payload) => api.post('/ner-curation/providers', payload),
    deleteChannelProvider: (id) => api.delete(`/ner-curation/providers/${encodeURIComponent(id)}`),
    warmupProvider: (providerId) => api.post(`/ner-curation/providers/${encodeURIComponent(providerId)}/warmup`),
    compilePreview: (payload) => api.post('/ner-curation/compile-preview', payload),
    applyInPlace: (kbId) => api.post(`/ner-curation/apply/${encodeURIComponent(kbId)}`),
    playground: (payload) => api.post('/ner-curation/playground', payload),
    benchmark: (payload) => api.post('/ner-curation/benchmark', payload),
    getPresets: () => api.get('/ner-curation/presets'),
    loadKbCorpus: (payload) => api.post('/ner-curation/corpus/from-kb', payload)
};
// Chat
export const chatApi = {
    createSession: () => api.post('/chat/sessions'),
    getSessionContext: (id) => api.get(`/chat/sessions/${encodeURIComponent(id)}/context`),
    deleteSession: (id) => api.delete(`/chat/sessions/${id}`),
    getCapabilities: () => api.get('/chat/capabilities'),
    getTools: () => api.get('/chat/tools'),
    getConfig: () => api.get('/chat/config'),
    saveConfig: (data) => api.post('/chat/config', data),
    streamUrl: `${API_URL}/chat/stream`
};
// FileSystem
export const fileSystemApi = {
    browse: (path = '', folderOnly = false) => api.get('/FileSystem/browse', { params: { path, folderOnly } }),
    mkdir: (path) => api.post('/FileSystem/mkdir', { path }),
    readText: (path, sourcePath = '') => api.get('/FileSystem/read-text', { params: { path, sourcePath } }),
    writeText: (path, content, sourcePath = '') => api.post('/FileSystem/write-text', { path, content, sourcePath }),
    executeAction: (action, sourcePath, targetPath = null, recursive = false, sandBoxRoot = null) =>
        api.post('/FileSystem/action', { action, sourcePath, targetPath, recursive, sandBoxRoot }),
    upload: (path, formData, sourcePath = '') => api.post(`/FileSystem/upload?path=${encodeURIComponent(path)}&sourcePath=${encodeURIComponent(sourcePath || '')}`, formData, {
        headers: { 'Content-Type': 'multipart/form-data' }
    }),
    readRange: (path, startLine = 1, endLine = 200, sourcePath = '', config = {}, encoding = '') =>
        api.get('/FileSystem/read-range', { params: { path, startLine, endLine, sourcePath, ...(encoding && encoding !== 'auto' ? { encoding } : {}) }, ...config }),
    getMetadata: (path, sourcePath = '', encoding = '') =>
        api.get('/FileSystem/metadata', { params: { path, sourcePath, ...(encoding && encoding !== 'auto' ? { encoding } : {}) } }),
    getOutline: (path, sourcePath = '', encoding = '') =>
        api.get('/FileSystem/outline', { params: { path, sourcePath, ...(encoding && encoding !== 'auto' ? { encoding } : {}) } }),
    search: (query) => api.post('/FileSystem/search', query),
    searchLines: (payload, config = {}) => api.post('/FileSystem/search-lines', payload, config),
    findFiles: (sourceName = null, globPattern = '*', maxResults = 100) =>
        api.get('/FileSystem/find-files', { params: { sourceName, globPattern, maxResults } }),
    getDownloadUrl: (path, sourcePath = '') => `${API_URL}/FileSystem/download?path=${encodeURIComponent(path)}&sourcePath=${encodeURIComponent(sourcePath || '')}`,
    getDownloadZipUrl: (path, sourcePath = '') => `${API_URL}/FileSystem/download-zip?path=${encodeURIComponent(path)}&sourcePath=${encodeURIComponent(sourcePath || '')}`
};
export const documentReaderApi = {
    getMetadata: (document, encoding, signal) => api.get('/FileSystem/document/metadata', {
        params: { ...document, encoding: encoding === 'auto' ? undefined : encoding }, signal
    }),
    readText: (document, signal) => api.get('/FileSystem/document/read-text', { params: document, signal }),
    readRange: (document, startLine, endLine, encoding, config = {}) =>
        api.get('/FileSystem/document/read-range', {
            params: { ...document, startLine, endLine, encoding: encoding === 'auto' ? undefined : encoding }, ...config
        }),
    searchLines: (document, { pattern, isRegex, caseSensitive, maxMatches }, config) =>
        api.post('/FileSystem/document/search-lines', { pattern, isRegex, caseSensitive, maxMatches },
            { ...config, params: document }),
    getDownloadUrl: (document) => `${API_URL}/FileSystem/document/download?${new URLSearchParams(document)}`
};

// Logs
export const logsApi = {
    getFiles: () => api.get('/Logs/Files'),
    getFileContent: (name, tail = 300) => api.get(`/Logs/Files/${encodeURIComponent(name)}`, { params: { tail } }),
    getDownloadUrl: (name) => `${API_URL}/Logs/Files/${encodeURIComponent(name)}/download`,
    getOperations: (params) => api.get('/Logs/Operations', { params }),
    recordOperation: (data) => api.post('/Logs/Operations', data)
};
// ApiKeys (授权管理)
export const apiKeysApi = {
    getAll: () => api.get('/ApiKeys'),
    getMetaCatalog: () => api.get('/ApiKeys/meta-catalog'),
    create: (data) => api.post('/ApiKeys', data),
    update: (id, data) => api.put(`/ApiKeys/${encodeURIComponent(id)}`, data),
    toggle: (id, isEnabled) => api.patch(`/ApiKeys/${encodeURIComponent(id)}/toggle`, { isEnabled }),
    delete: (id) => api.delete(`/ApiKeys/${encodeURIComponent(id)}`)
};
// 知识库物理隔离与多模型调度 API (v3.3 规范)
export const knowledgeBasesApi = {
    getAll: () => api.get('/knowledge-bases'),
    getById: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}`),
    create: (data) => api.post('/knowledge-bases', data),
    update: (id, data) => api.put(`/knowledge-bases/${encodeURIComponent(id)}`, data),
    toggle: (id, enabled) => api.patch(`/knowledge-bases/${encodeURIComponent(id)}/toggle`, { enabled }),
    delete: (id) => api.delete(`/knowledge-bases/${encodeURIComponent(id)}`),
    getPaths: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/paths`),
    getBatchPaths: (kbIds) => api.post('/knowledge-bases/paths', { knowledgeBaseIds: kbIds }),
    getConnectors: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/connectors`),
    addConnector: (id, data) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/connectors`, data),
    updateConnector: (id, connectorId, data) => api.put(`/knowledge-bases/${encodeURIComponent(id)}/connectors/${encodeURIComponent(connectorId)}`, data),
    deleteConnector: (id, connectorId, cascade = true) => api.delete(`/knowledge-bases/${encodeURIComponent(id)}/connectors/${encodeURIComponent(connectorId)}`, { params: { cascade } }),
    getFolderReconciliation: (id, connectorId, includeExcluded) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/connectors/${encodeURIComponent(connectorId)}/reconciliation`, {
        params: includeExcluded ? { includeExcluded: true } : undefined
    }),
    applyFolderReconciliation: (id, connectorId, reconciliationToken, confirmReconciliation, includeExcluded) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/jobs`, {
        connectorId, reconciliationToken, confirmReconciliation, includeExcluded
    }),
    triggerSync: (id, connectorId) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/jobs`, { connectorId }),
    getEmbeddingSpecs: () => api.get('/knowledge-bases/embedding-specs'),
    createEmbeddingSpec: (spec) => api.post('/knowledge-bases/embedding-specs', spec),
    updateEmbeddingSpec: (specId, spec) => api.put(`/knowledge-bases/embedding-specs/${encodeURIComponent(specId)}`, spec),
    deleteEmbeddingSpec: (specId) => api.delete(`/knowledge-bases/embedding-specs/${encodeURIComponent(specId)}`),
    getChunkingSpecs: (includeLegacy = false) => api.get('/knowledge-bases/chunking-specs', { params: { includeLegacy } }),
    getChunkingSpec: (specId) => api.get(`/knowledge-bases/chunking-specs/${encodeURIComponent(specId)}`),
    getChunkingDefaults: () => api.get('/knowledge-bases/chunking-specs/defaults'),
    saveChunkingDefaults: (defaults) => api.put('/knowledge-bases/chunking-specs/defaults', defaults),
    createChunkingSpec: (spec) => api.post('/knowledge-bases/chunking-specs', spec),
    updateChunkingSpec: (specId, spec) => api.put(`/knowledge-bases/chunking-specs/${encodeURIComponent(specId)}`, spec),
    deleteChunkingSpec: (specId) => api.delete(`/knowledge-bases/chunking-specs/${encodeURIComponent(specId)}`),
    checkDrift: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/drift`),
    reindex: (id, data = {}) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/reindex`, data),
    getReindexStatus: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/reindex/status`),
    rollbackReindex: (id) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/reindex/rollback`),
    rechunk: (id, data = {}) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/rechunk`, data),
    unbindModel: (id) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/unbind-model`),
    getJob: (jobId) => api.get(`/jobs/${encodeURIComponent(jobId)}`),
    listJobs: (kbId = null) => api.get('/jobs', { params: { knowledgeBaseId: kbId } }),
    getActiveJobs: (kbId = null) => api.get('/jobs/active', { params: kbId ? { knowledgeBaseId: kbId } : undefined }),
    getJobHistory: (kbId = null) => api.get('/jobs/history', { params: kbId ? { knowledgeBaseId: kbId } : undefined }),
    cancelJob: (jobId) => api.post(`/jobs/${encodeURIComponent(jobId)}/cancel`),
    deleteJob: (jobId) => api.delete(`/jobs/${encodeURIComponent(jobId)}`),
    pruneJobs: (params) => api.post('/jobs/prune', null, { params }),
    // 词法倒排自检与修复
    getLexicalIndexStatus: (id) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/lexical-index`),
    backfillLexicalIndex: (id, data = {}) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/lexical-index/backfill`, null, { params: data }),
    repairLexicalIndex: (id) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/lexical-index/repair`),
    // Documents & Chunks CRUD
    getDocuments: (id, params, signal) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/documents`, { params, signal }),
    getDocument: (id, docId) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/documents/${encodeURIComponent(docId)}`),
    createDocument: (id, data) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/documents`, data),
    deleteDocument: (id, docId) => api.delete(`/knowledge-bases/${encodeURIComponent(id)}/documents/${encodeURIComponent(docId)}`),
    rechunkDocument: (id, docId, enableOcr = false, startPage = null, maxPages = null) => {
        let url = `/knowledge-bases/${encodeURIComponent(id)}/documents/${encodeURIComponent(docId)}/rechunk?enableOcr=${enableOcr}`;
        if (startPage) url += `&startPage=${startPage}`;
        if (maxPages) url += `&maxPages=${maxPages}`;
        return api.post(url, null, { timeout: 600000 });
    },
    ocrDocument: (id, docId, startPage = null, maxPages = null) => {
        let url = `/knowledge-bases/${encodeURIComponent(id)}/documents/${encodeURIComponent(docId)}/ocr`;
        const params = [];
        if (startPage) params.push(`startPage=${startPage}`);
        if (maxPages) params.push(`maxPages=${maxPages}`);
        if (params.length > 0) url += `?${params.join('&')}`;
        return api.post(url, null, { timeout: 600000 });
    },
    getChunks: (id, params) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/chunks`, { params }),
    getChunk: (id, chunkId) => api.get(`/knowledge-bases/${encodeURIComponent(id)}/chunks/${encodeURIComponent(chunkId)}`),
    createChunk: (id, data) => api.post(`/knowledge-bases/${encodeURIComponent(id)}/chunks`, data),
    updateChunk: (id, chunkId, data) => api.put(`/knowledge-bases/${encodeURIComponent(id)}/chunks/${encodeURIComponent(chunkId)}`, data),
    toggleChunk: (id, chunkId, enabled) => api.patch(`/knowledge-bases/${encodeURIComponent(id)}/chunks/${encodeURIComponent(chunkId)}/toggle`, { enabled }),
    deleteChunk: (id, chunkId) => api.delete(`/knowledge-bases/${encodeURIComponent(id)}/chunks/${encodeURIComponent(chunkId)}`),
    // P2 挂载漂移治理（首版只报告；清理/重绑需用户在面板中显式确认）
    reconcile: () => api.post('/knowledge-bases/reconcile'),
    getLatestReconcile: () => api.get('/knowledge-bases/reconcile/latest'),
    rebindConnector: (data) => api.post('/knowledge-bases/reconcile/rebind', data),
    cleanupOrphan: (data) => api.post('/knowledge-bases/reconcile/cleanup', data),
    getLinkEvents: (take = 50) => api.get('/knowledge-bases/link-events', { params: { take } })
};

// 快速书架模式 API
export const bookshelvesApi = {
    getMeta: () => api.get('/bookshelves/meta'),
    getTemplates: () => api.get('/bookshelves/templates'),
    getAll: () => api.get('/bookshelves'),
    create: (data) => api.post('/bookshelves', data),
    update: (id, data) => api.put(`/bookshelves/${encodeURIComponent(id)}`, data),
    delete: (id) => api.delete(`/bookshelves/${encodeURIComponent(id)}`),
    listBooks: (id, params) => api.get(`/bookshelves/${encodeURIComponent(id)}/books`, { params }),
    getBook: (id, bookId) => api.get(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}`),
    uploadBook: (id, file, { conflictPolicy = 'prompt', autoProcess = 'none', onUploadProgress } = {}) => {
        const formData = new FormData();
        formData.append('file', file);
        return api.post(`/bookshelves/${encodeURIComponent(id)}/books`, formData, {
            params: { conflictPolicy, autoProcess },
            headers: { 'Content-Type': 'multipart/form-data' },
            timeout: 600000,
            onUploadProgress
        });
    },
    deleteBook: (id, bookId) => api.delete(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}`),
    updateBookConfig: (id, bookId, data) => api.put(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/config`, data),
    chunkBook: (id, bookId, data = {}) => api.post(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/chunk`, data, { timeout: 600000 }),
    embedBook: (id, bookId) => api.post(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/embed`, null, { timeout: 600000 }),
    buildBookGraph: (id, bookId, params = {}) => api.post(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/graph`, null, { params, timeout: 600000 }),
    verifyBook: (id, bookId) => api.get(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/verify`),
    compareBook: (id, bookId, data) => api.post(`/bookshelves/${encodeURIComponent(id)}/books/${encodeURIComponent(bookId)}/compare`, data)
};

// 跨知识库受控单轨检索与证据链 API
export const knowledgeBaseSearchApi = {
    search: (data, config) => api.post('/knowledge-base-search', data, config),
    getStatus: (config) => api.get('/knowledge-base-search/status', config),
    readEvidence: (data) => api.post('/knowledge-evidence/read', data),
    answer: (data) => api.post('/knowledge-answers', data)
};

export default api;
