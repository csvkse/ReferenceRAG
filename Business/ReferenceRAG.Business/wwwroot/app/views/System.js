import { defineComponent as _defineComponent } from 'vue';
import { ref, computed, h, onMounted, onUnmounted, reactive } from 'vue';
import { useMessage, useDialog, NTag } from 'naive-ui';
import { CheckmarkCircleOutline, AlertCircleOutline, WarningOutline, RefreshOutline, TrashOutline } from '@vicons/ionicons5';
import { systemApi, indexJobsApi, performanceApi, gpuApi } from '/app/api/index.js';
const component = /*@__PURE__*/ _defineComponent({
    __name: 'System',
    setup(__props, { expose: __expose }) {
        __expose();
        const message = useMessage();
        const dialog = useDialog();
        // Status
        const statusLoading = ref(false);
        const systemStatus = ref(null);
        const indexMetrics = ref(null);
        // Query Metrics
        const metricsLoading = ref(false);
        const queryMetrics = ref(null);
        // System Metrics
        const systemMetricsLoading = ref(false);
        const systemMetrics = ref(null);
        // Alerts
        const alertsLoading = ref(false);
        const alerts = ref([]);
        // Health
        const healthLoading = ref(false);
        const healthResult = ref(null);
        const checkingAlerts = ref(false);
        // Active Jobs
        const jobsLoading = ref(false);
        const activeJobs = ref([]);
        const stoppingJobs = reactive({});
        // Completed Jobs
        const completedJobsLoading = ref(false);
        const completedJobs = ref([]);
        const clearingJobs = ref(false);
        // Search Phase Trace
        const traceLoading = ref(false);
        const resettingTrace = ref(false);
        const searchTrace = ref(null);
        const p95Tag = (val, count) => {
            if (count === 0)
                return '—';
            const type = val > 500 ? 'error' : val > 200 ? 'warning' : 'success';
            return h(NTag, { type, size: 'small', round: true }, () => `${val} ms`);
        };
        const fmtMs = (val, count) => count > 0 ? `${val} ms` : '—';
        const traceColumns = [
            { title: '阶段', key: 'name', width: 180 },
            { title: '样本数', key: 'count', width: 80, align: 'center' },
            {
                title: '均值', key: 'avg', width: 90, align: 'right',
                render: (row) => fmtMs(Math.round(row.avg), row.count)
            },
            {
                title: 'P50', key: 'p50', width: 90, align: 'right',
                render: (row) => fmtMs(row.p50, row.count)
            },
            {
                title: 'P95', key: 'p95', width: 110, align: 'right',
                render: (row) => p95Tag(row.p95, row.count)
            },
            {
                title: 'P99', key: 'p99', width: 90, align: 'right',
                render: (row) => fmtMs(row.p99, row.count)
            },
            {
                title: '最大', key: 'max', width: 90, align: 'right',
                render: (row) => fmtMs(row.max, row.count)
            }
        ];
        const flatStats = (s) => ({
            count: s.count, avg: s.average, p50: s.p50, p95: s.p95, p99: s.p99, max: s.max
        });
        const traceTableData = computed(() => {
            if (!searchTrace.value)
                return [];
            const t = searchTrace.value;
            return [
                { name: 'ONNX 推理', ...flatStats(t.embed) },
                { name: '标题搜索', ...flatStats(t.title) },
                { name: '向量检索', ...flatStats(t.vector) },
                { name: '混合搜索（BM25+向量）', ...flatStats(t.hybrid) },
                { name: '图扩展', ...flatStats(t.graph) },
                { name: 'Cross-Encoder 重排', ...flatStats(t.rerank) },
            ];
        });
        let refreshInterval = null;
        const getStatusColor = (status) => {
            switch (status) {
                case 'healthy': return '#18a058';
                case 'degraded': return '#f0a020';
                case 'unhealthy': return '#d03050';
                default: return '#909399';
            }
        };
        const getStatusIcon = (status) => {
            switch (status) {
                case 'healthy': return CheckmarkCircleOutline;
                case 'degraded': return WarningOutline;
                case 'unhealthy': return AlertCircleOutline;
                default: return WarningOutline;
            }
        };
        const getStatusText = (status) => {
            switch (status) {
                case 'healthy': return '健康';
                case 'degraded': return '降级';
                case 'unhealthy': return '异常';
                default: return '未知';
            }
        };
        const getAlertSeverityType = (severity) => {
            switch (severity) {
                case 'Critical': return 'error';
                case 'Warning': return 'warning';
                case 'Info': return 'info';
                default: return 'default';
            }
        };
        const getJobStatusType = (status) => {
            switch (status) {
                case 'Running': return 'success';
                case 'Pending': return 'info';
                case 'Completed': return 'success';
                case 'Failed': return 'error';
                case 'Cancelled': return 'warning';
                default: return 'default';
            }
        };
        const getProgressStatus = (status) => {
            switch (status) {
                case 'Completed': return 'success';
                case 'Failed': return 'error';
                case 'Cancelled': return 'warning';
                default: return 'default';
            }
        };
        const truncateFileName = (fileName, maxLength = 50) => {
            if (fileName.length <= maxLength)
                return fileName;
            return '...' + fileName.slice(-(maxLength - 3));
        };
        const formatBytes = (bytes) => {
            if (bytes === 0)
                return '0 B';
            const k = 1024;
            const sizes = ['B', 'KB', 'MB', 'GB', 'TB'];
            const i = Math.floor(Math.log(bytes) / Math.log(k));
            return parseFloat((bytes / Math.pow(k, i)).toFixed(2)) + ' ' + sizes[i];
        };
        const formatUptime = (seconds) => {
            const s = Math.max(0, Math.floor(seconds || 0));
            const days = Math.floor(s / 86400);
            const hours = Math.floor((s % 86400) / 3600);
            const mins = Math.floor((s % 3600) / 60);
            const secs = s % 60;
            if (days > 0)
                return `${days}天 ${hours}小时`;
            if (hours > 0)
                return `${hours}小时 ${mins}分钟`;
            if (mins > 0)
                return `${mins}分钟`;
            return `${secs}秒`;
        };
        const parseTimeSpanToSeconds = (ts) => {
            if (typeof ts === 'number') return ts;
            if (!ts || typeof ts !== 'string') return 0;
            try {
                const dotParts = ts.split('.');
                let days = 0;
                let timeStr = ts;
                if (dotParts.length > 1 && !dotParts[0].includes(':')) {
                    days = parseInt(dotParts[0], 10) || 0;
                    timeStr = dotParts.slice(1).join('.');
                }
                const parts = timeStr.split(':');
                if (parts.length >= 3) {
                    const hours = parseInt(parts[0], 10) || 0;
                    const mins = parseInt(parts[1], 10) || 0;
                    const secs = parseFloat(parts[2]) || 0;
                    return Math.floor(days * 86400 + hours * 3600 + mins * 60 + secs);
                }
            } catch (e) {
                console.warn('Failed to parse TimeSpan uptime:', e);
            }
            return 0;
        };
        const normalizeSystemMetrics = (raw) => {
            if (!raw) return raw;
            const data = { ...raw };
            if (data.memoryUsedBytes === undefined && data.memoryUsageMB !== undefined) {
                data.memoryUsedBytes = data.memoryUsageMB * 1024 * 1024;
            }
            if (data.uptimeSeconds === undefined && data.uptime) {
                data.uptimeSeconds = parseTimeSpanToSeconds(data.uptime);
            }
            return data;
        };
        const formatTime = (timestamp) => {
            if (!timestamp)
                return '-';
            return new Date(timestamp).toLocaleString('zh-CN');
        };
        const loadStatus = async () => {
            statusLoading.value = true;
            try {
                const response = await systemApi.getStatus();
                systemStatus.value = response.data;
                indexMetrics.value = response.data?.index;
                if (response.data?.system && !systemMetrics.value) {
                    systemMetrics.value = normalizeSystemMetrics(response.data.system);
                }
            }
            catch (error) {
                console.error('Failed to load status:', error);
            }
            finally {
                statusLoading.value = false;
            }
        };
        const loadQueryMetrics = async () => {
            metricsLoading.value = true;
            try {
                const response = await systemApi.getMetricsSummary();
                queryMetrics.value = response.data;
            }
            catch (error) {
                console.error('Failed to load query metrics:', error);
            }
            finally {
                metricsLoading.value = false;
            }
        };
        const loadSystemMetrics = async () => {
            systemMetricsLoading.value = true;
            try {
                const response = await systemApi.getMetrics();
                systemMetrics.value = normalizeSystemMetrics(response.data);
            }
            catch (error) {
                console.error('Failed to load system metrics:', error);
            }
            finally {
                systemMetricsLoading.value = false;
            }
        };
        const loadAlerts = async () => {
            alertsLoading.value = true;
            try {
                const response = await systemApi.getAlerts?.();
                alerts.value = response.data || [];
            }
            catch (error) {
                console.error('Failed to load alerts:', error);
                alerts.value = [];
            }
            finally {
                alertsLoading.value = false;
            }
        };
        const loadActiveJobs = async () => {
            jobsLoading.value = true;
            try {
                const response = await indexJobsApi.getActive();
                activeJobs.value = response.data || [];
            }
            catch (error) {
                console.error('Failed to load active jobs:', error);
                activeJobs.value = [];
            }
            finally {
                jobsLoading.value = false;
            }
        };
        const checkHealth = async () => {
            healthLoading.value = true;
            try {
                const response = await systemApi.getHealth();
                healthResult.value = response.data;
                message.success('健康检查完成');
            }
            catch (error) {
                console.error('Health check failed:', error);
                message.error('健康检查失败');
            }
            finally {
                healthLoading.value = false;
            }
        };
        const checkAlerts = async () => {
            checkingAlerts.value = true;
            try {
                const response = await systemApi.checkAlerts?.();
                message.success(`检测到 ${response.data?.length || 0} 个告警`);
                await loadAlerts();
            }
            catch (error) {
                console.error('Alert check failed:', error);
                message.error('告警检查失败');
            }
            finally {
                checkingAlerts.value = false;
            }
        };
        const handleStopJob = async (jobId) => {
            dialog.warning({
                title: '确认中断任务',
                content: `确定要中断索引任务 ${jobId} 吗？已处理的文件将保留。`,
                positiveText: '确认中断',
                negativeText: '取消',
                onPositiveClick: async () => {
                    stoppingJobs[jobId] = true;
                    try {
                        await indexJobsApi.cancelJob(jobId);
                        message.success(`任务 ${jobId} 已中断`);
                        await loadActiveJobs();
                        await loadCompletedJobs();
                    }
                    catch (error) {
                        console.error('Stop job failed:', error);
                        message.error(`中断任务失败: ${error.response?.data?.error || error.message}`);
                    }
                    finally {
                        stoppingJobs[jobId] = false;
                    }
                }
            });
        };
        const loadCompletedJobs = async () => {
            completedJobsLoading.value = true;
            try {
                const response = await indexJobsApi.getHistory();
                completedJobs.value = response.data || [];
            }
            catch (error) {
                console.error('Failed to load completed jobs:', error);
                completedJobs.value = [];
            }
            finally {
                completedJobsLoading.value = false;
            }
        };
        const handleClearCompletedJobs = () => {
            dialog.warning({
                title: '确认清空记录',
                content: '确定要清空所有已完成/已取消的索引任务记录吗？',
                positiveText: '确认清空',
                negativeText: '取消',
                onPositiveClick: async () => {
                    clearingJobs.value = true;
                    try {
                        await indexJobsApi.clearHistory();
                        message.success('已清空所有已完成的索引任务记录');
                        completedJobs.value = [];
                    }
                    catch (error) {
                        console.error('Clear completed jobs failed:', error);
                        message.error(`清空失败: ${error.response?.data?.error || error.message}`);
                    }
                    finally {
                        clearingJobs.value = false;
                    }
                }
            });
        };
        const loadSearchTrace = async () => {
            traceLoading.value = true;
            try {
                const res = await performanceApi.getSearchTrace();
                searchTrace.value = res.data;
            }
            catch (e) {
                console.error('Failed to load search trace:', e);
            }
            finally {
                traceLoading.value = false;
            }
        };
        const handleResetTrace = () => {
            dialog.warning({
                title: '确认重置追踪统计',
                content: '重置后所有阶段耗时数据将清零，不可恢复。',
                positiveText: '确认重置',
                negativeText: '取消',
                onPositiveClick: async () => {
                    resettingTrace.value = true;
                    try {
                        await performanceApi.resetSearchTrace();
                        searchTrace.value = null;
                        message.success('追踪统计已重置');
                    }
                    catch (e) {
                        message.error('重置失败');
                    }
                    finally {
                        resettingTrace.value = false;
                    }
                }
            });
        };
        // GPU Memory & Sessions
        const gpuLoading = ref(false);
        const gpuShrinking = ref(false);
        const gpuMemory = ref(null);
        const gpuSessions = ref([]);

        // Alert Rules & Raw Telemetry
        const alertRulesLoading = ref(false);
        const alertRules = ref([]);
        const showAddRuleModal = ref(false);
        const addingRule = ref(false);
        const newRuleForm = ref({
            name: '',
            description: '',
            condition: '',
            severity: 'Warning',
            threshold: 100
        });
        const alertSeverityOptions = [
            { label: 'Info (提示)', value: 'Info' },
            { label: 'Warning (警告)', value: 'Warning' },
            { label: 'Critical (严重)', value: 'Critical' }
        ];
        const rawMetricsLoading = ref(false);
        const rawMetrics = ref([]);
        const showRawMetrics = ref(false);
        const restartingService = ref(false);

        const loadGpuStatus = async () => {
            gpuLoading.value = true;
            try {
                const [memRes, sessRes] = await Promise.allSettled([
                    gpuApi.getMemory(),
                    gpuApi.getSessions()
                ]);
                if (memRes.status === 'fulfilled' && memRes.value?.data) {
                    gpuMemory.value = memRes.value.data;
                }
                if (sessRes.status === 'fulfilled' && sessRes.value?.data && typeof sessRes.value.data === 'object') {
                    const dict = sessRes.value.data;
                    gpuSessions.value = Object.entries(dict).map(([k, v]) => ({ key: k, ...(v || {}) }));
                }
            } catch (e) {
                console.warn('[System] 获取 GPU 状态失败:', e);
            } finally {
                gpuLoading.value = false;
            }
        };

        const handleShrinkGpu = async (sessionName = null) => {
            gpuShrinking.value = true;
            try {
                const res = await gpuApi.shrink(sessionName);
                message.success(res.data?.message || (sessionName ? `已请求释放会话 ${sessionName}` : '已触发全局显存释放'));
                await loadGpuStatus();
            } catch (e) {
                message.error(e.response?.data?.error || '触发显存释放失败');
            } finally {
                gpuShrinking.value = false;
            }
        };

        const loadAlertRules = async () => {
            alertRulesLoading.value = true;
            try {
                const res = await systemApi.getAlertRules();
                alertRules.value = Array.isArray(res.data) ? res.data : [];
            } catch (e) {
                console.warn('[System] 获取告警规则失败:', e);
            } finally {
                alertRulesLoading.value = false;
            }
        };

        const openAddRuleModal = () => {
            newRuleForm.value = { name: '', description: '', condition: '', severity: 'Warning', threshold: 100 };
            showAddRuleModal.value = true;
        };

        const handleAddAlertRule = async () => {
            if (!newRuleForm.value.name?.trim()) {
                message.warning('请输入告警规则名称');
                return;
            }
            addingRule.value = true;
            try {
                await systemApi.addAlertRule({
                    name: newRuleForm.value.name.trim(),
                    description: newRuleForm.value.description?.trim() || '',
                    condition: newRuleForm.value.condition?.trim() || '',
                    severity: newRuleForm.value.severity || 'Warning',
                    threshold: Number(newRuleForm.value.threshold ?? 0)
                });
                message.success(`告警规则 "${newRuleForm.value.name}" 已添加`);
                showAddRuleModal.value = false;
                await loadAlertRules();
            } catch (e) {
                message.error(e.response?.data?.error || '添加告警规则失败');
            } finally {
                addingRule.value = false;
            }
        };

        const handleDeleteAlertRule = async (ruleName) => {
            if (!ruleName) return;
            try {
                await systemApi.deleteAlertRule(ruleName);
                message.success(`已删除告警规则 "${ruleName}"`);
                await loadAlertRules();
            } catch (e) {
                message.error(e.response?.data?.error || '删除告警规则失败');
            }
        };

        const loadRawMetrics = async () => {
            rawMetricsLoading.value = true;
            try {
                const [rawRes, idxRes] = await Promise.allSettled([
                    systemApi.getRawMetrics(),
                    systemApi.getIndexMetrics()
                ]);
                if (rawRes.status === 'fulfilled' && rawRes.value?.data && typeof rawRes.value.data === 'object') {
                    rawMetrics.value = Object.entries(rawRes.value.data).map(([k, v]) => ({ key: k, ...(v || {}) }));
                }
                if (idxRes.status === 'fulfilled' && idxRes.value?.data && !indexMetrics.value) {
                    indexMetrics.value = idxRes.value.data;
                }
            } catch (e) {
                console.warn('[System] 获取原始指标失败:', e);
            } finally {
                rawMetricsLoading.value = false;
            }
        };

        const handleRestartService = () => {
            dialog.warning({
                title: '确认重启服务',
                content: '确定触发 ReferenceRAG 服务优雅重启吗？（仅以系统服务模式运行时支持热重启，重启期间连接将短暂中断。）',
                positiveText: '确认重启',
                negativeText: '取消',
                onPositiveClick: async () => {
                    restartingService.value = true;
                    try {
                        const res = await systemApi.restart();
                        message.success(res.data?.message || '服务重启指令已提交');
                    } catch (e) {
                        message.error(e.response?.data?.error || '重启服务失败');
                    } finally {
                        restartingService.value = false;
                    }
                }
            });
        };

        const loadAll = async () => {
            await Promise.allSettled([
                loadStatus(), loadQueryMetrics(), loadSystemMetrics(), loadAlerts(),
                loadActiveJobs(), loadCompletedJobs(), loadSearchTrace(),
                loadGpuStatus(), loadAlertRules(), loadRawMetrics()
            ]);
        };
        let isUnmounted = false;
        const scheduleRefresh = async () => {
            if (isUnmounted) return;
            await loadAll();
            if (isUnmounted) return;
            refreshInterval = window.setTimeout(scheduleRefresh, 30000);
        };
        onMounted(() => {
            isUnmounted = false;
            scheduleRefresh();
        });
        onUnmounted(() => {
            isUnmounted = true;
            if (refreshInterval) {
                clearTimeout(refreshInterval);
                refreshInterval = null;
            }
        });
        const __returned__ = { message, dialog, statusLoading, systemStatus, indexMetrics, metricsLoading, queryMetrics, systemMetricsLoading, systemMetrics, alertsLoading, alerts, healthLoading, healthResult, checkingAlerts, jobsLoading, activeJobs, stoppingJobs, completedJobsLoading, completedJobs, clearingJobs, traceLoading, resettingTrace, searchTrace, p95Tag, fmtMs, traceColumns, flatStats, traceTableData, gpuLoading, gpuShrinking, gpuMemory, gpuSessions, alertRulesLoading, alertRules, showAddRuleModal, addingRule, newRuleForm, alertSeverityOptions, rawMetricsLoading, rawMetrics, showRawMetrics, restartingService, get refreshInterval() { return refreshInterval; }, set refreshInterval(v) { refreshInterval = v; }, getStatusColor, getStatusIcon, getStatusText, getAlertSeverityType, getJobStatusType, getProgressStatus, truncateFileName, formatBytes, formatUptime, formatTime, loadStatus, loadQueryMetrics, loadSystemMetrics, loadAlerts, loadActiveJobs, checkHealth, checkAlerts, handleStopJob, loadCompletedJobs, handleClearCompletedJobs, loadSearchTrace, handleResetTrace, loadGpuStatus, handleShrinkGpu, loadAlertRules, openAddRuleModal, handleAddAlertRule, handleDeleteAlertRule, loadRawMetrics, handleRestartService, loadAll, get NTag() { return NTag; }, get RefreshOutline() { return RefreshOutline; }, get TrashOutline() { return TrashOutline; } };
        return __returned__;
    }
});

component.template = "\n  <n-space vertical :size=\"20\">\n    <!-- System Status -->\n    <n-card title=\"系统状态\">\n      <n-spin :show=\"statusLoading\">\n        <n-grid cols=\"1 s:2 m:4\" responsive=\"screen\" :x-gap=\"20\">\n          <n-gi>\n            <n-statistic label=\"系统状态\">\n              <template #prefix>\n                <n-icon :color=\"getStatusColor(systemStatus?.status)\">\n                  <component :is=\"getStatusIcon(systemStatus?.status)\" />\n                </n-icon>\n              </template>\n              <span :style=\"{ color: getStatusColor(systemStatus?.status) }\">\n                {{ getStatusText(systemStatus?.status) }}\n              </span>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"活动告警\" :value=\"systemStatus?.activeAlerts?.length || 0\">\n              <template #suffix>\n                <n-text depth=\"3\">个</n-text>\n              </template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"总文件数\" :value=\"indexMetrics?.totalFiles || 0\" />\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"总切片数\" :value=\"indexMetrics?.totalChunks || 0\" />\n          </n-gi>\n        </n-grid>\n      </n-spin>\n    </n-card>\n\n    <!-- Active Index Jobs -->\n    <n-card title=\"正在进行的系统任务 (长时任务监控)\">\n      <template #header-extra>\n        <n-button text @click=\"loadActiveJobs\">\n          <template #icon><n-icon :component=\"RefreshOutline\" /></template>\n          刷新\n        </n-button>\n      </template>\n      <n-spin :show=\"jobsLoading\">\n        <n-empty v-if=\"!activeJobs?.length\" description=\"暂无正在进行的系统任务\" />\n        <n-list v-else>\n          <n-list-item v-for=\"job in activeJobs\" :key=\"job.jobId\">\n            <n-thing>\n              <template #header>\n                <n-space align=\"center\">\n                  <n-tag :type=\"getJobStatusType(job.status)\" size=\"small\">\n                    {{ job.status }}\n                  </n-tag>\n                  <n-tag v-if=\"job.jobType\" size=\"small\" type=\"primary\" secondary>{{ job.jobType }}</n-tag>\n<n-text strong>任务 {{ job.jobId }}</n-text>\n                  <n-text depth=\"3\" style=\"font-size: 12px\">\n                    ({{ job.sources?.join(', ') || '所有源' }})\n                  </n-text>\n                </n-space>\n              </template>\n              <template #description>\n                <n-space vertical :size=\"8\">\n                  <n-progress\n                    type=\"line\"\n                    :percentage=\"job.progressPercent\"\n                    :status=\"getProgressStatus(job.status)\"\n                    :indicator-placement=\"'inside'\"\n                  />\n                  <n-space>\n                    <n-text depth=\"3\">\n                      进度: {{ job.processedFiles }} / {{ job.totalFiles }} 文件\n                    </n-text>\n                    <n-text depth=\"3\" v-if=\"job.currentFile\">\n                      | 当前: {{ truncateFileName(job.currentFile) }}\n                    </n-text>\n                    <n-text depth=\"3\" v-if=\"job.errors > 0\">\n                      | 错误: <n-text type=\"error\">{{ job.errors }}</n-text>\n                    </n-text>\n                  </n-space>\n                  <n-space v-if=\"job.startTime\">\n                    <n-text depth=\"3\">\n                      开始时间: {{ formatTime(job.startTime) }}\n                    </n-text>\n                    <n-text depth=\"3\" v-if=\"job.duration\">\n                      | 已用时: {{ job.duration }}\n                    </n-text>\n                  </n-space>\n<n-text v-if=\"job.errorMessage\" type=\"error\">失败原因: {{ job.errorMessage }}</n-text>\n                </n-space>\n              </template>\n              <template #header-extra>\n                <n-button\n                  v-if=\"job.status === 'Running' || job.status === 'Pending'\"\n                  type=\"error\"\n                  size=\"small\"\n                  :loading=\"stoppingJobs[job.jobId]\"\n                  @click=\"handleStopJob(job.jobId)\"\n                >\n                  中断任务\n                </n-button>\n              </template>\n            </n-thing>\n          </n-list-item>\n        </n-list>\n      </n-spin>\n    </n-card>\n\n    <!-- Completed Index Jobs -->\n    <n-card>\n      <template #header>\n        <n-space align=\"center\">\n          <n-text>系统任务历史</n-text>\n          <n-tag size=\"small\" type=\"info\">最多保留 20 条</n-tag>\n        </n-space>\n      </template>\n      <template #header-extra>\n        <n-space>\n          <n-button\n            type=\"error\"\n            text\n            :disabled=\"!completedJobs?.length\"\n            :loading=\"clearingJobs\"\n            @click=\"handleClearCompletedJobs\"\n          >\n            <template #icon><n-icon :component=\"TrashOutline\" /></template>\n            清空记录\n          </n-button>\n        </n-space>\n      </template>\n      <n-spin :show=\"jobsLoading\">\n        <n-empty v-if=\"!completedJobs?.length\" description=\"暂无任务历史记录\" />\n        <n-list v-else>\n          <n-list-item v-for=\"job in completedJobs\" :key=\"job.jobId\">\n            <n-thing>\n              <template #header>\n                <n-space align=\"center\">\n                  <n-tag :type=\"getJobStatusType(job.status)\" size=\"small\">\n                    {{ job.status === 'Completed' ? '已完成' : job.status === 'Failed' ? '失败' : '已取消' }}\n                  </n-tag>\n                  <n-tag v-if=\"job.jobType\" size=\"small\" type=\"primary\" secondary>{{ job.jobType }}</n-tag>\n                  <n-text strong>任务 {{ job.jobId }}</n-text>\n                  <n-text depth=\"3\" style=\"font-size: 12px\">\n                    ({{ job.sources?.join(', ') || '所有源' }})\n                  </n-text>\n                </n-space>\n              </template>\n              <template #description>\n                <n-space>\n                  <n-text depth=\"3\">\n                    处理: {{ job.processedFiles }} / {{ job.totalFiles }} 文件\n                  </n-text>\n                  <n-text depth=\"3\" v-if=\"job.errors > 0\">\n                    | 错误: <n-text type=\"error\">{{ job.errors }}</n-text>\n                  </n-text>\n                  <n-text depth=\"3\" v-if=\"job.duration\">\n                    | 耗时: {{ job.duration }}\n                  </n-text>\n                </n-space>\n<n-text v-if=\"job.errorMessage\" type=\"error\">失败原因: {{ job.errorMessage }}</n-text>\n              </template>\n              <template #header-extra>\n                <n-text depth=\"3\" style=\"font-size: 12px\">\n                  {{ formatTime(job.endTime) }}\n                </n-text>\n              </template>\n            </n-thing>\n          </n-list-item>\n        </n-list>\n      </n-spin>\n    </n-card>\n\n    <!-- Query Metrics -->\n    <n-card title=\"查询指标\">\n      <n-spin :show=\"metricsLoading\">\n        <n-grid cols=\"2 s:3 m:5\" responsive=\"screen\" :x-gap=\"20\">\n          <n-gi>\n            <n-statistic label=\"总查询次数\" :value=\"queryMetrics?.totalQueries || 0\" />\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"平均延迟\">\n              <template #default>\n                {{ (queryMetrics?.avgQueryLatencyMs || 0).toFixed(1) }}\n              </template>\n              <template #suffix>ms</template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"P95延迟\">\n              <template #default>\n                {{ (queryMetrics?.p95QueryLatencyMs || 0).toFixed(1) }}\n              </template>\n              <template #suffix>ms</template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"P99延迟\">\n              <template #default>\n                {{ (queryMetrics?.p99QueryLatencyMs || 0).toFixed(1) }}\n              </template>\n              <template #suffix>ms</template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"平均结果数\">\n              <template #default>\n                {{ (queryMetrics?.avgResultsPerQuery || 0).toFixed(1) }}\n              </template>\n            </n-statistic>\n          </n-gi>\n        </n-grid>\n      </n-spin>\n    </n-card>\n\n    <!-- Search Phase Trace -->\n    <n-card>\n      <template #header>\n        <n-space align=\"center\">\n          <n-text>请求追踪统计</n-text>\n          <n-tag v-if=\"searchTrace && searchTrace.totalSearches > 0\" size=\"small\" type=\"info\">\n            共 {{ searchTrace.totalSearches }} 次搜索\n          </n-tag>\n        </n-space>\n      </template>\n      <template #header-extra>\n        <n-space>\n          <n-button text @click=\"loadSearchTrace\">\n            <template #icon><n-icon :component=\"RefreshOutline\" /></template>\n            刷新\n          </n-button>\n          <n-button text type=\"error\" :loading=\"resettingTrace\" @click=\"handleResetTrace\">\n            <template #icon><n-icon :component=\"TrashOutline\" /></template>\n            重置\n          </n-button>\n        </n-space>\n      </template>\n      <n-spin :show=\"traceLoading\">\n        <n-empty v-if=\"!searchTrace || searchTrace.totalSearches === 0\" description=\"尚无搜索追踪记录\" />\n        <n-data-table\n          v-else\n          :columns=\"traceColumns\"\n          :scroll-x=\"730\"\n          :data=\"traceTableData\"\n          size=\"small\"\n          :bordered=\"false\"\n        />\n      </n-spin>\n    </n-card>\n\n    <!-- System Metrics -->\n    <n-card title=\"系统资源\">\n      <n-spin :show=\"systemMetricsLoading\">\n        <n-grid cols=\"1 s:2 m:4\" responsive=\"screen\" :x-gap=\"20\">\n          <n-gi>\n            <n-statistic label=\"CPU使用率\">\n              <template #default>\n                {{ (systemMetrics?.cpuUsagePercent || 0).toFixed(1) }}\n              </template>\n              <template #suffix>%</template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"内存使用\">\n              <template #default>\n                {{ formatBytes(systemMetrics?.memoryUsedBytes || 0) }}\n              </template>\n              <template #suffix>\n                <n-text depth=\"3\">/ {{ formatBytes(systemMetrics?.memoryTotalBytes || 0) }}</n-text>\n              </template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"磁盘使用\">\n              <template #default>\n                {{ formatBytes(systemMetrics?.diskUsedBytes || 0) }}\n              </template>\n              <template #suffix>\n                <n-text depth=\"3\">/ {{ formatBytes(systemMetrics?.diskTotalBytes || 0) }}</n-text>\n              </template>\n            </n-statistic>\n          </n-gi>\n          <n-gi>\n            <n-statistic label=\"运行时间\">\n              <template #default>\n                {{ formatUptime(systemMetrics?.uptimeSeconds || 0) }}\n              </template>\n            </n-statistic>\n          </n-gi>\n        </n-grid>\n      </n-spin>\n    </n-card>\n\n    <!-- Active Alerts -->\n    <n-card title=\"活动告警\">\n      <template #header-extra>\n        <n-button text @click=\"loadAlerts\">\n          <template #icon><n-icon :component=\"RefreshOutline\" /></template>\n          刷新\n        </n-button>\n      </template>\n      <n-spin :show=\"alertsLoading\">\n        <n-empty v-if=\"!alerts?.length\" description=\"暂无活动告警\" />\n        <n-list v-else>\n          <n-list-item v-for=\"alert in alerts\" :key=\"alert.ruleName || alert.name\">\n            <n-thing>\n              <template #header>\n                <n-space align=\"center\">\n                  <n-tag :type=\"getAlertSeverityType(alert.severity)\" size=\"small\">\n                    {{ alert.severity }}\n                  </n-tag>\n                  <n-text>{{ alert.ruleName || alert.name }}</n-text>\n                </n-space>\n              </template>\n              <template #description>\n                <n-text depth=\"3\">{{ alert.description || alert.message }}</n-text>\n              </template>\n              <template #header-extra>\n                <n-text depth=\"3\" style=\"font-size: 12px\">\n                  {{ formatTime(alert.triggeredAt) }}\n                </n-text>\n              </template>\n            </n-thing>\n          </n-list-item>\n        </n-list>\n      </n-spin>\n    </n-card>\n\n\n    <!-- GPU Memory & Sessions -->\n    <n-card title=\"GPU 显存与推理会话管理 (VRAM)\">\n      <template #header-extra>\n        <n-space>\n          <n-button text @click=\"loadGpuStatus\" :loading=\"gpuLoading\">\n            <template #icon><n-icon :component=\"RefreshOutline\" /></template>\n            刷新\n          </n-button>\n          <n-popconfirm @positive-click=\"handleShrinkGpu(null)\">\n            <template #trigger>\n              <n-button size=\"small\" type=\"warning\" secondary :loading=\"gpuShrinking\">全部显存释放 (Shrink)</n-button>\n            </template>\n            确定触发所有空闲模型推理会话释放显存吗？\n          </n-popconfirm>\n        </n-space>\n      </template>\n      <n-spin :show=\"gpuLoading\">\n        <n-grid cols=\"2 s:3 m:5\" responsive=\"screen\" :x-gap=\"16\" style=\"margin-bottom: 12px;\">\n          <n-gi><n-statistic label=\"已用显存\" :value=\"gpuMemory?.usedMB ?? 0\"><template #suffix>MB</template></n-statistic></n-gi>\n          <n-gi><n-statistic label=\"可用 / 总显存\" :value=\"gpuMemory?.freeMB ?? 0\"><template #suffix>/ {{ gpuMemory?.totalMB ?? 0 }} MB</template></n-statistic></n-gi>\n          <n-gi><n-statistic label=\"显存占用率\" :value=\"(gpuMemory?.usagePercent ?? 0).toFixed(1)\"><template #suffix>%</template></n-statistic></n-gi>\n          <n-gi><n-statistic label=\"GPU 利用率\" :value=\"gpuMemory?.gpuUtilization ?? 0\"><template #suffix>%</template></n-statistic></n-gi>\n          <n-gi><n-statistic label=\"核心温度\" :value=\"gpuMemory?.temperature ?? 0\"><template #suffix>°C</template></n-statistic></n-gi>\n        </n-grid>\n        <n-divider style=\"margin: 8px 0\">驻留会话 ({{ gpuSessions.length }})</n-divider>\n        <n-empty v-if=\"!gpuSessions.length\" description=\"暂无已注册 GPU 推理会话\" />\n        <n-list v-else size=\"small\">\n          <n-list-item v-for=\"s in gpuSessions\" :key=\"s.key || s.name\">\n            <n-thing>\n              <template #header>\n                <n-space align=\"center\">\n                  <n-tag size=\"tiny\" :type=\"s.isActive ? 'success' : 'default'\">{{ s.isActive ? '活跃' : '空闲' }}</n-tag>\n                  <strong>{{ s.name || s.key }}</strong>\n                  <n-text depth=\"3\" style=\"font-size: 12px\">Device #{{ s.deviceId ?? 0 }} | 活跃并发: {{ s.activeInferenceCount ?? 0 }}</n-text>\n                </n-space>\n              </template>\n              <template #header-extra>\n                <n-button size=\"tiny\" type=\"warning\" secondary :loading=\"gpuShrinking\" @click=\"handleShrinkGpu(s.name || s.key)\">释放显存</n-button>\n              </template>\n            </n-thing>\n          </n-list-item>\n        </n-list>\n      </n-spin>\n    </n-card>\n\n    <!-- Alert Rules Management -->\n    <n-card title=\"告警规则配置\">\n      <template #header-extra>\n        <n-space>\n          <n-button text @click=\"loadAlertRules\">刷新</n-button>\n          <n-button size=\"small\" type=\"primary\" secondary @click=\"openAddRuleModal\">+ 新增告警规则</n-button>\n        </n-space>\n      </template>\n      <n-spin :show=\"alertRulesLoading\">\n        <n-empty v-if=\"!alertRules.length\" description=\"暂无告警规则\" />\n        <n-list v-else size=\"small\">\n          <n-list-item v-for=\"rule in alertRules\" :key=\"rule.name\">\n            <n-thing>\n              <template #header>\n                <n-space align=\"center\">\n                  <n-tag size=\"tiny\" :type=\"getAlertSeverityType(rule.severity)\">{{ rule.severity }}</n-tag>\n                  <strong>{{ rule.name }}</strong>\n                  <n-text depth=\"3\" style=\"font-size: 12px\">阈值: {{ rule.threshold }} | 条件: {{ rule.condition || '-' }}</n-text>\n                </n-space>\n              </template>\n              <template #description>\n                <n-text depth=\"3\">{{ rule.description }}</n-text>\n              </template>\n              <template #header-extra>\n                <n-popconfirm @positive-click=\"handleDeleteAlertRule(rule.name)\">\n                  <template #trigger>\n                    <n-button size=\"tiny\" type=\"error\" text>删除</n-button>\n                  </template>\n                  确定删除告警规则 {{ rule.name }} 吗？\n                </n-popconfirm>\n              </template>\n            </n-thing>\n          </n-list-item>\n        </n-list>\n      </n-spin>\n    </n-card>\n\n    <!-- Raw Metrics Inspection -->\n    <n-card title=\"系统原始遥测指标 (Raw Metrics)\">\n      <template #header-extra>\n        <n-space>\n          <n-button size=\"small\" secondary @click=\"showRawMetrics = !showRawMetrics\">{{ showRawMetrics ? '收起指标列表' : '展开全部指标 (' + rawMetrics.length + ')' }}</n-button>\n          <n-button text :loading=\"rawMetricsLoading\" @click=\"loadRawMetrics\">刷新</n-button>\n        </n-space>\n      </template>\n      <div v-if=\"!showRawMetrics\" style=\"font-size: 12px; opacity: 0.75;\">已采集 {{ rawMetrics.length }} 项底层指标（Counter / Gauge / Histogram），点击右上角展开详情。</div>\n      <n-list v-else size=\"small\" style=\"max-height: 280px; overflow-y: auto;\">\n        <n-list-item v-for=\"m in rawMetrics\" :key=\"m.key || m.name\">\n          <n-space justify=\"space-between\" align=\"center\" style=\"width: 100%;\">\n            <n-space align=\"center\">\n              <n-tag size=\"tiny\" type=\"info\">{{ m.type }}</n-tag>\n              <code>{{ m.name || m.key }}</code>\n            </n-space>\n            <strong>{{ m.value }}</strong>\n          </n-space>\n        </n-list-item>\n      </n-list>\n    </n-card>\n\n    <!-- Health Check -->\n    <n-card title=\"健康检查\">\n      <n-space>\n        <n-button type=\"primary\" :loading=\"healthLoading\" @click=\"checkHealth\">\n          执行健康检查\n        </n-button>\n        <n-button @click=\"checkAlerts\" :loading=\"checkingAlerts\">\n          检查告警\n        </n-button>\n        <n-button type=\"error\" secondary :loading=\"restartingService\" @click=\"handleRestartService\">\n          重启后端服务\n        </n-button>\n      </n-space>\n      <n-card v-if=\"healthResult\" size=\"small\" style=\"margin-top: 16px\">\n        <n-descriptions :column=\"3\" label-placement=\"left\">\n          <n-descriptions-item label=\"状态\">\n            <n-tag :type=\"healthResult.status === 'healthy' ? 'success' : 'error'\">\n              {{ healthResult.status }}\n            </n-tag>\n          </n-descriptions-item>\n          <n-descriptions-item label=\"版本\">{{ healthResult.version }}</n-descriptions-item>\n          <n-descriptions-item label=\"检查时间\">{{ formatTime(healthResult.timestamp) }}</n-descriptions-item>\n        </n-descriptions>\n      </n-card>\n    </n-card>\n\n    <n-modal v-model:show=\"showAddRuleModal\" preset=\"card\" title=\"新增系统告警规则\" style=\"width: 520px; max-width: 95vw;\">\n      <n-form label-placement=\"left\" label-width=\"95\" size=\"small\">\n        <n-form-item label=\"规则名称\" required><n-input v-model:value=\"newRuleForm.name\" placeholder=\"如 HighQueryLatency 或自定义规则名\" /></n-form-item>\n        <n-form-item label=\"级别\"><n-select v-model:value=\"newRuleForm.severity\" :options=\"alertSeverityOptions\" /></n-form-item>\n        <n-form-item label=\"阈值\"><n-input-number v-model:value=\"newRuleForm.threshold\" style=\"width: 100%\" /></n-form-item>\n        <n-form-item label=\"条件表达式\"><n-input v-model:value=\"newRuleForm.condition\" placeholder=\"如 p95_query_latency_ms > 200\" /></n-form-item>\n        <n-form-item label=\"规则描述\"><n-input v-model:value=\"newRuleForm.description\" placeholder=\"规则触发原因说明\" /></n-form-item>\n      </n-form>\n      <template #footer>\n        <n-space justify=\"end\">\n          <n-button @click=\"showAddRuleModal = false\">取消</n-button>\n          <n-button type=\"primary\" :loading=\"addingRule\" @click=\"handleAddAlertRule\">保存规则</n-button>\n        </n-space>\n      </template>\n    </n-modal>\n  </n-space>\n";
export default component;
