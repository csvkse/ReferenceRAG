import { defineComponent as _defineComponent, ref, computed, watch, onMounted, onActivated, onUnmounted, nextTick } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import {
    useMessage, useThemeVars, NSpace, NCard, NInput, NInputNumber, NButton, NIcon, NTag, NText,
    NRadioGroup, NRadioButton, NSpin, NAlert, NEmpty, NTooltip, NBreadcrumb,
    NBreadcrumbItem, NTabs, NTabPane, NVirtualList, NSwitch, NDrawer, NDrawerContent, NPopover
} from 'naive-ui';
import {
    BookOutline, FolderOutline, RefreshOutline, DocumentTextOutline,
    CloseOutline, OpenOutline, ArrowDownOutline, SearchOutline
} from '@vicons/ionicons5';
import { marked } from 'marked';
import { fileSystemApi, sourcesApi, graphApi, knowledgeBaseSearchApi, bm25IndexApi } from '/app/api/index.js';
import { ReaderStateMachine, ReaderState } from '/app/services/reader/ReaderStateMachine.js';
import { ReaderTier, ReaderStrategyFactory, ViewerMode, TIER_LIMITS } from '/app/services/reader/ReaderViewerStrategy.js';
import { VirtualListAdapter } from '/app/services/reader/VirtualListAdapter.js';
import { ReaderViewportSentinel } from '/app/services/reader/ReaderViewportSentinel.js';
import { ReaderWindowStrategy } from '/app/services/reader/ReaderWindowStrategy.js';
import { resolveContinuationAction, shouldFocusNewChunk, shouldRestoreAnchor } from '/app/services/reader/ContinuationPolicy.js';
import { shouldPrefetch } from '/app/services/reader/PrefetchPolicy.js';
import { LayoutPreferenceKey, readLayoutPreference, writeLayoutPreference } from '/app/services/reader/LayoutPreference.js';
import { TextLayout, resolveLineStyle, resolveGutterStyle, resolveRowStyle, splitHighlightSegments } from '/app/services/reader/TextLayoutStrategy.js';
import { ReaderSearchEngine, EntityTypeLabels, EntityTrieMatcher, resolveEntityMeta } from '/app/services/reader/ReaderSearchEngine.js';
import { useBreakpoints } from '/core/responsive.js';

const component = /*@__PURE__*/ _defineComponent({
    name: 'Reader',
    setup(__props, { expose: __expose }) {
        __expose();
        const router = useRouter();
        const route = useRoute();
        const message = useMessage();
        const themeVars = useThemeVars();

        const virtualListRef = ref(null);
        const markdownContainerRef = ref(null);
        const stateMachine = new ReaderStateMachine();

        const currentPath = ref('');
        const currentSource = ref('');
        const fileName = ref('');
        const totalLines = ref(0);
        const fileSizeBytes = ref(0);
        const isMarkdownFile = ref(false);

        // 分级自适应双轨流式状态
        const isStreamingWindow = ref(false);
        const windowStartLine = ref(1);
        const windowEndLine = ref(1);
        const loadingMore = ref(false);
        const loadMoreDirection = ref(''); // 'prev' | 'next'
        const streamingTier = ref(ReaderTier.FULL);
        const autoLoadEnabled = ref(true);
        const lastLoadedHint = ref('');

        // 视图展示模式与换行控制（折行偏好跨会话持久化；排版策略复用 TextLayoutStrategy 支持 pre-wrap）
        const viewerMode = ref(ViewerMode.CODE);
        const wrapLines = ref(readLayoutPreference(LayoutPreferenceKey.READER_WRAP, true));
        watch(wrapLines, (value) => {
            writeLayoutPreference(LayoutPreferenceKey.READER_WRAP, value);
        });
        const lineTextStyle = computed(() => resolveLineStyle(
            wrapLines.value ? TextLayout.WRAP : TextLayout.NO_WRAP
        ));
        const lineGutterBaseStyle = resolveGutterStyle();
        const lineRowBaseStyle = resolveRowStyle();

        // 目标定位行与高亮词
        const targetLine = ref(1);
        const highlightQuery = ref('');
        const isRegexHighlight = ref(false);
        const lineJumpInput = ref(1);
        const isLinePulsing = ref(false);
        const getHighlightSegments = (text) => splitHighlightSegments(text, highlightQuery.value, isRegexHighlight.value);

        // 状态机状态
        const loading = ref(false);
        const errorMessage = ref('');

        // 数据载荷
        const fileLines = ref([]);
        const rawContent = ref('');
        const renderedHtml = ref('');
        const headings = ref([]);
        const siblingFiles = ref([]);

        // 侧边栏折叠与激活 Tab（移动端默认折叠以保证正文视口宽度）
        const { isMobile } = useBreakpoints();
        const sidebarTab = ref('toc');
        const sidebarCollapsed = ref(isMobile.value);
        const mobileDrawerVisible = ref(false);
        watch(isMobile, (mobile) => {
            sidebarCollapsed.value = mobile;
        });

        // 沉浸全屏模式 (Zen Mode / Focus Mode + OS Fullscreen)
        const isZenMode = ref(false);
        const isOsFullscreen = ref(false);
        const toggleZenMode = () => {
            isZenMode.value = !isZenMode.value;
            if (!isZenMode.value && document.fullscreenElement) {
                document.exitFullscreen().catch(() => {});
            }
            nextTick(() => {
                window.dispatchEvent(new Event('resize'));
            });
        };
        const toggleOsFullscreen = async () => {
            try {
                if (!document.fullscreenElement) {
                    isZenMode.value = true;
                    await document.documentElement.requestFullscreen();
                } else {
                    await document.exitFullscreen();
                }
            } catch (e) {
                console.debug('OS 全屏切换受限:', e?.message);
            }
        };
        const handleFullscreenChange = () => {
            isOsFullscreen.value = Boolean(document.fullscreenElement);
        };

        // 页面内关键字搜索浮窗 (In-Reader Find Widget)
        const findWidgetVisible = ref(false);
        const findQuery = ref('');
        const findIsRegex = ref(false);
        const findHits = ref([]);
        const activeHitIndex = ref(-1);

        const toggleFindWidget = () => {
            findWidgetVisible.value = !findWidgetVisible.value;
            if (findWidgetVisible.value && highlightQuery.value) {
                findQuery.value = highlightQuery.value;
                findIsRegex.value = isRegexHighlight.value;
                executeFindSearch();
            }
        };

        const executeFindSearch = () => {
            if (!findQuery.value.trim()) {
                findHits.value = [];
                activeHitIndex.value = -1;
                highlightQuery.value = '';
                return;
            }
            highlightQuery.value = findQuery.value;
            isRegexHighlight.value = findIsRegex.value;
            findHits.value = ReaderSearchEngine.findKeywordMatches(fileLines.value, findQuery.value, findIsRegex.value);
            if (findHits.value.length > 0) {
                activeHitIndex.value = 0;
                scrollToTargetLine(findHits.value[0].line, true);
            } else {
                activeHitIndex.value = -1;
            }
        };

        const handleFindNext = () => {
            if (findHits.value.length === 0) return;
            activeHitIndex.value = (activeHitIndex.value + 1) % findHits.value.length;
            scrollToTargetLine(findHits.value[activeHitIndex.value].line, true);
        };

        const handleFindPrev = () => {
            if (findHits.value.length === 0) return;
            activeHitIndex.value = (activeHitIndex.value - 1 + findHits.value.length) % findHits.value.length;
            scrollToTargetLine(findHits.value[activeHitIndex.value].line, true);
        };

        const handleFindClose = () => {
            findWidgetVisible.value = false;
        };

        // 流式大文件跨窗口全局搜索（穿透未载入分块）
        const globalSearching = ref(false);
        const handleGlobalStreamingSearch = async () => {
            const q = findQuery.value.trim();
            if (!q || !currentPath.value) return;
            globalSearching.value = true;
            try {
                highlightQuery.value = q;
                isRegexHighlight.value = findIsRegex.value;
                const res = await fileSystemApi.search({
                    query: q,
                    isRegex: findIsRegex.value,
                    caseSensitive: false,
                    sourceName: currentSource.value || undefined,
                    globPattern: fileName.value || '*',
                    maxFiles: 10,
                    maxMatchesPerFile: 200
                });
                const files = res.data?.files || [];
                const targetFile = files.find(f => f.fullPath === currentPath.value || f.fileName === fileName.value) || files[0];
                const matches = targetFile?.matches || [];
                if (matches.length > 0) {
                    findHits.value = matches.map(m => ({
                        line: m.lineNumber,
                        lineIndex: -1,
                        matchText: m.text || q,
                        charOffset: 0
                    }));
                    activeHitIndex.value = 0;
                    await scrollToTargetLine(findHits.value[0].line, true);
                    message.success(`全局穿透检索命中 ${findHits.value.length} 处`);
                } else {
                    message.info('全局文件内未找到匹配项');
                }
            } catch (err) {
                console.warn('流式全局搜索失败:', err);
                message.warning('全局搜索失败，已保留当前窗口检索');
            } finally {
                globalSearching.value = false;
            }
        };

        // 文档内语义搜索 (责任链三层降级：语义向量 -> BM25 词法 -> 单文件上下文兜底)
        const semanticQuery = ref('');
        const semanticSearching = ref(false);
        const semanticHits = ref([]);
        const handleSemanticSearch = async () => {
            const q = semanticQuery.value.trim();
            if (!q) return;
            semanticSearching.value = true;
            semanticHits.value = [];
            try {
                // Tier 1: 语义/混合检索
                try {
                    const res = await knowledgeBaseSearchApi.search({
                        query: q,
                        topK: 6,
                        mode: 'hybrid',
                        folders: currentPath.value ? [currentPath.value] : []
                    });
                    const hits = res.data?.hits || [];
                    if (hits.length > 0) {
                        semanticHits.value = hits.map(h => ({
                            chunkId: h.chunkId,
                            startLine: h.startLine || 1,
                            endLine: h.endLine || (h.startLine || 1),
                            score: h.score,
                            sourceLabel: '语义向量',
                            text: h.excerpt || h.content || ''
                        }));
                        return;
                    }
                } catch (vecErr) {
                    console.debug('[SemanticFallback] 向量检索不可用，降级 BM25:', vecErr?.message);
                }

                // Tier 2: BM25 词法检索兜底
                try {
                    const bmRes = await bm25IndexApi.search(q, 6);
                    const bmItems = (bmRes.data?.results || []).filter(item =>
                        !fileName.value || (item.filePath || '').includes(fileName.value)
                    );
                    if (bmItems.length > 0) {
                        semanticHits.value = bmItems.map(item => ({
                            chunkId: item.chunkId || item.id,
                            startLine: item.startLine || 1,
                            endLine: item.endLine || (item.startLine || 1),
                            score: item.score ? Math.min(1, item.score / 10) : null,
                            sourceLabel: 'BM25词法',
                            text: item.content || item.snippet || ''
                        }));
                        return;
                    }
                } catch (bmErr) {
                    console.debug('[SemanticFallback] BM25 不可用，降级单文件词法聚合:', bmErr?.message);
                }

                // Tier 3: 单文件词法上下文聚合（内存 + 空格分词）
                const terms = q.split(/\s+/).filter(t => t.length >= 1);
                const lines = fileLines.value || [];
                const matchedLines = new Set();
                for (const t of terms) {
                    const m = ReaderSearchEngine.findKeywordMatches(lines, t, false, 30);
                    m.forEach(hit => matchedLines.add(hit.line));
                }

                if (matchedLines.size > 0) {
                    const sorted = Array.from(matchedLines).sort((a, b) => a - b).slice(0, 6);
                    semanticHits.value = sorted.map(lineNum => {
                        const startL = Math.max(1, lineNum - 1);
                        const endL = Math.min(totalLines.value || lineNum + 2, lineNum + 2);
                        const snippet = lines.filter(l => l.line >= startL && l.line <= endL).map(l => l.text).join(' ');
                        return {
                            chunkId: `local-${lineNum}`,
                            startLine: startL,
                            endLine: endL,
                            score: null,
                            sourceLabel: '全文兜底',
                            text: snippet
                        };
                    });
                } else {
                    message.info('当前文档未匹配到相关段落');
                }
            } finally {
                semanticSearching.value = false;
            }
        };

        const handleSemanticHitClick = (hit) => {
            if (hit?.startLine) {
                scrollToTargetLine(hit.startLine, true);
                if (isMobile.value) {
                    mobileDrawerVisible.value = false;
                }
            }
        };

        // 实体识别与标注 (NER & Hover Card - Trie O(N) 匹配 + 图谱/实时抽取)
        const nerEnabled = ref(false);
        const nerLoading = ref(false);
        const knownEntities = ref([]);
        let nerGeneration = 0;

        const entityTrieMatcher = computed(() => new EntityTrieMatcher(knownEntities.value));

        const loadDocumentEntities = async () => {
            if (!nerEnabled.value || !currentPath.value) return;
            const gen = ++nerGeneration;
            const targetPath = currentPath.value;
            nerLoading.value = true;
            try {
                const res = await graphApi.documentEntities(targetPath, undefined, 80);
                if (gen !== nerGeneration || targetPath !== currentPath.value) return;
                const list = res.data?.entities || [];
                knownEntities.value = list.map(e => {
                    const name = e.name ?? e.Name ?? '';
                    const type = e.type ?? e.Type ?? 'TERM';
                    const frequency = e.frequency ?? e.Frequency ?? 1;
                    const description = e.description ?? e.Description ?? '文档关联实体';
                    return {
                        name,
                        type,
                        frequency,
                        description,
                        meta: resolveEntityMeta(type)
                    };
                }).filter(e => e.name);
            } catch (e) {
                console.debug('获取文档实体失败（静默降级）:', e?.message);
            } finally {
                if (gen === nerGeneration) nerLoading.value = false;
            }
        };

        watch(nerEnabled, (val) => {
            if (val) {
                loadDocumentEntities();
            }
        });

        watch(currentPath, (newPath, oldPath) => {
            if (newPath !== oldPath) {
                knownEntities.value = [];
                if (nerEnabled.value && newPath) {
                    loadDocumentEntities();
                }
            }
        });

        const searchEntityInDocument = (name) => {
            if (!name) return;
            findWidgetVisible.value = true;
            findQuery.value = name;
            findIsRegex.value = false;
            executeFindSearch();
        };

        const openEntityInGraph = (name) => {
            if (!name) return;
            router.push({ name: 'Graph', query: { q: name } }).catch(() => {});
        };

        // 书籍/文本阅读字号调节
        const readerFontSize = ref(14);
        const adjustFontSize = (delta) => {
            readerFontSize.value = Math.min(22, Math.max(12, readerFontSize.value + delta));
        };

        // 增强高亮与实体片段生成器（Trie O(N) 单次线性扫描）
        const getLineSegments = (text) => {
            if (!nerEnabled.value || knownEntities.value.length === 0) {
                return splitHighlightSegments(text, highlightQuery.value, isRegexHighlight.value).map(s => ({
                    text: s.text,
                    isKeyword: s.match,
                    entity: null
                }));
            }
            return ReaderSearchEngine.splitSegmentsWithEntities(
                text, highlightQuery.value, isRegexHighlight.value, entityTrieMatcher.value
            );
        };

        // ------------------------------------------------------------------
        // 适配器 / 策略 / 观察者：把视口、数据供给与并发控制从视图层剥离
        // ------------------------------------------------------------------
        const viewerAdapter = new VirtualListAdapter({
            getInstance: () => virtualListRef.value,
            getItems: () => fileLines.value,
            itemSize: 28
        });
        const windowStrategy = new ReaderWindowStrategy({
            maxLines: TIER_LIMITS.MAX_LOADED_LINES
        });
        const viewportSentinel = new ReaderViewportSentinel({
            onReachEnd: () => {
                // 窗口重置 / 任意行跳转期间禁止自动续读，避免定位滚动被误判为「贴底」
                if (loading.value || !autoLoadEnabled.value || !isStreamingWindow.value || loadingMore.value) return;
                if (windowEndLine.value >= totalLines.value) return;
                if (!stateMachine.can('EXPAND_NEXT')) return;
                handleLoadMore('next', { auto: true });
            },
            onReachStart: () => {
                // 触顶自动向上续读：prepend 后由锚点补偿保持视口，不会打断阅读
                if (loading.value || !autoLoadEnabled.value || !isStreamingWindow.value || loadingMore.value) return;
                if (windowStartLine.value <= 1) return;
                if (!stateMachine.can('EXPAND_PREV')) return;
                handleLoadMore('prev', { auto: true });
            }
        });

        const attachViewportSentinel = () => {
            try {
                const container = viewerAdapter.getScrollContainer();
                // 虚拟列表用 transform 定位可见块，浏览器 scroll anchoring 的锚点
                // 选择会被 transform/尺寸变化等抑制触发器打断，且可能与手动补偿叠加。
                // 显式关闭后由 restoreAnchor 统一负责视口稳定。
                container.style.overflowAnchor = 'none';
                viewportSentinel.attach(container);
            } catch (err) {
                // 首次渲染时虚拟列表可能尚未挂载，由 loadStreamingWindow 成功后重试
                console.debug('[Reader] 视口哨兵挂载延后:', err?.message);
            }
        };

        const breadcrumbParts = computed(() => {
            if (!currentPath.value) return [];
            const parts = currentPath.value.split('/').filter(Boolean);
            return parts.map((name, idx) => ({
                name,
                path: '/' + parts.slice(0, idx + 1).join('/')
            }));
        });

        const formatBytes = (bytes) => {
            if (!bytes || bytes <= 0) return '0 B';
            const units = ['B', 'KB', 'MB', 'GB'];
            const i = Math.floor(Math.log(bytes) / Math.log(1024));
            return (bytes / Math.pow(1024, i)).toFixed(1) + ' ' + units[i];
        };

        // 平滑滚动定位目标行（统一走 VirtualListAdapter，杜绝静默失败）
        const scrollToTargetLine = async (lineNum, highlight = false) => {
            if (!lineNum || lineNum < 1) return;
            targetLine.value = lineNum;
            lineJumpInput.value = lineNum;

            // 若在流式模式下且目标行超出当前已载入的窗口范围，先拉取包含该行的窗口
            if (isStreamingWindow.value && (lineNum < windowStartLine.value || lineNum > windowEndLine.value)) {
                await loadStreamingWindow(lineNum, true);
                return;
            }

            if (ReaderStrategyFactory.isLineBasedMode(viewerMode.value)) {
                const itemIndex = fileLines.value.findIndex(item => item.line === lineNum);
                if (itemIndex >= 0) {
                    try {
                        // 任意行跳转可能是上万行的长距离定位，采用瞬时滚动，
                        // 避免长动画期间产生大量 scroll 事件干扰视口哨兵。
                        viewerAdapter.scrollToIndex(itemIndex, { behavior: 'auto' });
                    } catch (err) {
                        console.warn('[Reader] 目标行定位失败:', err?.message);
                    }
                }
            } else if (viewerMode.value === ViewerMode.MARKDOWN) {
                const container = markdownContainerRef.value || document;
                const el = ReaderSearchEngine.findNearestMarkdownAnchor(container, lineNum) || document.getElementById(`line-${lineNum}`);
                if (el) {
                    el.scrollIntoView({ behavior: 'smooth', block: 'center' });
                    if (highlight) {
                        const prevBg = el.style.background;
                        el.style.transition = 'background 0.4s ease';
                        el.style.background = 'rgba(255, 220, 40, 0.30)';
                        setTimeout(() => { el.style.background = prevBg || ''; }, 1400);
                    }
                }
            }

            if (highlight) {
                isLinePulsing.value = true;
                setTimeout(() => {
                    isLinePulsing.value = false;
                }, 1500);
            }
        };

        const handleJumpInputSubmit = async () => {
            if (lineJumpInput.value > 0) {
                await scrollToTargetLine(lineJumpInput.value, true);
            }
        };

        const handleTOCClick = async (heading) => {
            if (heading?.lineNumber) {
                await scrollToTargetLine(heading.lineNumber, true);
            }
        };

        const handleSelectSibling = (file) => {
            if (!file || file.isDirectory) return;
            const cleanSource = (currentSource.value && currentSource.value !== currentPath.value)
                ? currentSource.value
                : '';
            const nextQuery = {
                path: file.path,
                line: '1'
            };
            if (cleanSource) nextQuery.source = cleanSource;
            router.replace({ name: 'Reader', query: nextQuery }).catch(() => {});
            loadFile(file.path, cleanSource, 1, '', false);
        };

        const loadSiblingFiles = async (folderPath) => {
            try {
                const res = await fileSystemApi.browse(folderPath, false);
                if (res.data?.entries) {
                    siblingFiles.value = res.data.entries.filter(e => !e.isDirectory);
                }
            } catch (e) {
                console.warn('获取同级文件失败:', e);
            }
        };

        // 大文件流式滑动窗口加载核心函数
        const loadStreamingWindow = async (centerLine = 1, forceReset = true) => {
            loading.value = true;
            errorMessage.value = '';
            viewportSentinel.disarm();
            stateMachine.abortPending();
            windowStrategy.reset();
            try {
                const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
                const range = ReaderStrategyFactory.calculateWindowRange(centerLine, totalLines.value, TIER_LIMITS.DEFAULT_WINDOW_SIZE);
                const res = await fileSystemApi.readRange(currentPath.value, range.startLine, range.endLine, effectiveSourcePath);
                const data = res.data;

                windowStartLine.value = data.startLine || range.startLine;
                windowEndLine.value = data.endLine || (windowStartLine.value + (data.lines?.length || 0) - 1);

                const linesArr = (data.lines || []).map((text, idx) => ({
                    line: windowStartLine.value + idx,
                    text: text
                }));

                windowStrategy.rememberChunk(windowStartLine.value, windowEndLine.value, linesArr);
                fileLines.value = linesArr;
                rawContent.value = data.content || '';
                lastLoadedHint.value = `第 ${windowStartLine.value} ~ ${windowEndLine.value} 行`;

                // 大文件流式强制代码/源码视图，防止全局 marked AST 阻塞主线程
                viewerMode.value = ViewerMode.CODE;
                stateMachine.setReady(totalLines.value);

                await nextTick();
                attachViewportSentinel();
                await scrollToTargetLine(centerLine, true);
            } catch (err) {
                console.error('流式加载窗口失败:', err);
                const msg = err.response?.data?.error || err.message || '流式读取内容失败';
                errorMessage.value = msg;
                stateMachine.setError(msg);
            } finally {
                loading.value = false;
            }
        };

        // ------------------------------------------------------------------
        // 扩充当前流式窗口：追加 → 裁剪 → 视口锚定 / 定位 → 显式反馈
        // ------------------------------------------------------------------
        const handleLoadMore = async (direction, options = {}) => {
            const { auto = false } = options;
            if (loadingMore.value || !isStreamingWindow.value) return false;
            if (auto && !autoLoadEnabled.value) return false;

            const expansion = windowStrategy.expandRange(
                windowStartLine.value,
                windowEndLine.value,
                direction,
                TIER_LIMITS.DEFAULT_WINDOW_SIZE,
                totalLines.value
            );
            if (!expansion) return false;

            // 状态机 guard：加载中 / 锚定中的重复事件被确定性拒绝
            const ticket = stateMachine.beginExpansion(direction);
            if (!ticket) return false;

            loadingMore.value = true;
            loadMoreDirection.value = direction;
            viewportSentinel.disarm();

            try {
                const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';

                // 1. 行块缓存优先（回看时零 HTTP）
                let chunkLines = windowStrategy.resolveChunk(expansion.newChunkStart, expansion.newChunkEnd);
                if (!chunkLines) {
                    const config = ticket.signal ? { signal: ticket.signal } : {};
                    const res = await fileSystemApi.readRange(
                        currentPath.value,
                        expansion.newChunkStart,
                        expansion.newChunkEnd,
                        effectiveSourcePath,
                        config
                    );
                    chunkLines = (res.data?.lines || []).map((text, idx) => ({
                        line: expansion.newChunkStart + idx,
                        text: text
                    }));
                    windowStrategy.rememberChunk(expansion.newChunkStart, expansion.newChunkEnd, chunkLines);
                }

                // 2. 竞态校验：切换文件 / 新请求发起后，旧响应一律丢弃
                if (!stateMachine.isCurrent(ticket.generation)) {
                    console.info('[Reader] 丢弃过期的分块响应, generation =', ticket.generation);
                    stateMachine.finishExpansion();
                    return false;
                }
                if (chunkLines.length === 0) {
                    stateMachine.finishExpansion();
                    return false;
                }

                // 3. 数据变更前统一捕获锚点：向上扩充、向下追加触发裁剪时都需要补偿。
                // 自动续读由 scroll 事件同步触发，此刻虚拟列表尚未完成 scrollTop 变化后的
                // 重渲染（DOM 仍是旧视口的行），必须等一帧再捕获，否则锚点会落在旧行上。
                await new Promise(resolve => {
                    if (typeof requestAnimationFrame === 'function') {
                        requestAnimationFrame(() => resolve());
                    } else {
                        setTimeout(resolve, 0);
                    }
                });
                const anchor = viewerAdapter.captureAnchor();
                const action = resolveContinuationAction({ direction, auto });
                const firstNewLine = chunkLines[0].line;
                const lastChunkLine = chunkLines[chunkLines.length - 1].line;
                const merged = direction === 'prev'
                    ? [...chunkLines, ...fileLines.value]
                    : [...fileLines.value, ...chunkLines];

                // 4. 滑动窗口裁剪（内存恒定在 MAX_LOADED_LINES）
                const anchorLine = anchor?.line || targetLine.value || windowStartLine.value;
                const trimmed = windowStrategy.trim(merged, anchorLine, direction);
                fileLines.value = trimmed.lines;
                windowStartLine.value = trimmed.startLine;
                windowEndLine.value = trimmed.endLine;

                await nextTick();

                const loadedHint = direction === 'prev'
                    ? `第 ${trimmed.startLine} ~ ${lastChunkLine} 行`
                    : `第 ${firstNewLine} ~ ${trimmed.endLine} 行`;

                if (shouldFocusNewChunk(action)) {
                    // 5. 手动点击：明确的跳转意图，瞬时顶对齐到新块首行
                    const newIndex = fileLines.value.findIndex(item => item.line === firstNewLine);
                    let scrolled = false;
                    if (newIndex >= 0) {
                        try {
                            // 长距离 smooth 动画需数秒且连续点击会互相打断；
                            // 载入新分块属于「跳转」而非「阅读」，采用瞬时顶对齐，
                            // 视觉反馈由新块首行高亮脉冲 + toast + 最近载入标签承担。
                            const result = viewerAdapter.scrollToIndex(newIndex, { behavior: 'auto' });
                            scrolled = result.scrolled;
                            if (!scrolled) {
                                // 异常路径回退到平滑定位并等待一帧校验
                                viewerAdapter.scrollToIndex(newIndex, { behavior: 'smooth' });
                                await new Promise(resolve => setTimeout(resolve, 140));
                                scrolled = Math.abs(viewerAdapter.getViewport().scrollTop - result.before) > 1;
                            }
                            if (!scrolled) {
                                // 最终降级：直接写滚动容器 scrollTop
                                viewerAdapter.scrollToTop(newIndex * 28, 'auto');
                                scrolled = true;
                                console.warn('[Reader] scrollTo 未产生位移，已启用 scrollTop 降级通道');
                            }
                        } catch (err) {
                            console.error('[Reader] 视口定位失败:', err);
                        }
                    }

                    targetLine.value = firstNewLine;
                    lineJumpInput.value = firstNewLine;
                    isLinePulsing.value = true;
                    setTimeout(() => { isLinePulsing.value = false; }, 1500);
                    lastLoadedHint.value = loadedHint;
                    message.success(
                        `已载入第 ${firstNewLine} ~ ${trimmed.endLine} 行` +
                        (scrolled ? '，已定位至新内容' : '（视口定位失败，请手动滚动）')
                    );
                } else {
                    // 6. 自动续读 / 向上续读：只变更数据，保持视口不跳动
                    const restored = shouldRestoreAnchor(action)
                        ? viewerAdapter.restoreAnchor(anchor)
                        : false;
                    if (!restored && direction === 'prev') {
                        // 锚点行不可用时按插入行数估算补偿，避免视口整体上移
                        viewerAdapter.scrollToTop(
                            viewerAdapter.getViewport().scrollTop + chunkLines.length * 28,
                            'auto'
                        );
                        console.warn('[Reader] 锚点未能恢复，已按插入行数估算补偿');
                    }
                    lastLoadedHint.value = loadedHint;
                    if (!auto) {
                        message.success(`已向上扩充至第 ${trimmed.startLine} 行（视口已保持）`);
                    }
                }

                stateMachine.finishExpansion();
                attachViewportSentinel();
                return true;
            } catch (err) {
                if (err?.name === 'AbortError' || err?.code === 'ERR_CANCELED') {
                    console.info('[Reader] 分块请求已取消');
                    stateMachine.finishExpansion();
                    return false;
                }
                console.error('[Reader] 扩充窗口内容失败:', err);
                stateMachine.failExpansion(err);
                message.error('扩充窗口内容失败: ' + (err.response?.data?.error || err.message));
                return false;
            } finally {
                loadingMore.value = false;
                loadMoreDirection.value = '';
                // 不立即重新武装：等待用户下一次真实滚动，避免连续自动加载
                viewportSentinel.disarm();
            }
        };

        // 邻近预取：视口距边界不足一屏半时提前拉取相邻分块，正式加载直接命中 LRU
        const prefetchInFlight = new Set();
        const prefetchChunk = async (direction) => {
            if (!isStreamingWindow.value || loadingMore.value || !autoLoadEnabled.value) return;
            const step = TIER_LIMITS.DEFAULT_WINDOW_SIZE;
            let start;
            let end;
            if (direction === 'next') {
                if (windowEndLine.value >= totalLines.value) return;
                start = windowEndLine.value + 1;
                end = Math.min(totalLines.value, start + step - 1);
            } else {
                if (windowStartLine.value <= 1) return;
                end = windowStartLine.value - 1;
                start = Math.max(1, end - step + 1);
            }
            if (windowStrategy.resolveChunk(start, end)) return;
            const cacheKey = `${start}-${end}`;
            if (prefetchInFlight.has(cacheKey)) return;
            prefetchInFlight.add(cacheKey);
            try {
                const sourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
                const res = await fileSystemApi.readRange(currentPath.value, start, end, sourcePath);
                const lines = (res.data?.lines || []).map((text, idx) => ({ line: start + idx, text }));
                if (lines.length > 0) {
                    windowStrategy.rememberChunk(start, end, lines);
                }
            } catch (err) {
                // 预取失败不影响主流程，正式加载会再次请求
                console.debug('[Reader] 预取失败（忽略）:', err?.message);
            } finally {
                prefetchInFlight.delete(cacheKey);
            }
        };

        const handleVirtualScroll = () => {
            try {
                viewportSentinel.evaluate();
                const viewport = viewerAdapter.getViewport();
                const base = {
                    distanceFromEnd: viewport.distanceFromEnd,
                    scrollTop: viewport.scrollTop,
                    windowStart: windowStartLine.value,
                    windowEnd: windowEndLine.value,
                    totalLines: totalLines.value
                };
                if (shouldPrefetch({ ...base, direction: 'next' })) prefetchChunk('next');
                if (shouldPrefetch({ ...base, direction: 'prev' })) prefetchChunk('prev');
            } catch (err) {
                console.debug('[Reader] 视口检测跳过:', err?.message);
            }
        };

        // watch(immediate) 与 onMounted 会先后触发 loadFile；去重避免重复请求
        // 导致状态机在 LOADING / READY 之间抖动，进而使扩充 guard 被误拒。
        let activeLoadKey = '';
        let lastLoadStartAt = 0;

        // 核心加载函数 (自适应双轨分级管道)
        const loadFile = async (path, source = '', targetLineNum = 1, highlight = '', isRegex = false) => {
            if (!path) return;
            const cleanSource = (source && source !== path) ? source : '';
            const requestKey = `${path}|${cleanSource}|${targetLineNum}|${highlight}|${Boolean(isRegex)}`;
            if (activeLoadKey === requestKey &&
                (loading.value || Date.now() - lastLoadStartAt < 1500)) {
                return;
            }
            activeLoadKey = requestKey;
            lastLoadStartAt = Date.now();

            // 智能路径寻址：若传入为相对路径或文件名，自动探测匹配已配置数据源
            let targetPath = path.replace(/\\/g, '/');
            if (!targetPath.startsWith('/') && !targetPath.includes(':/')) {
                try {
                    const sourcesRes = await sourcesApi.getAll();
                    const allSources = sourcesRes.data || [];
                    for (const s of allSources) {
                        const sRoot = (s.path || s.Path || '').replace(/\\/g, '/').replace(/\/$/, '');
                        if (sRoot) {
                            const candidate = `${sRoot}/${targetPath}`;
                            try {
                                const probeRes = await fileSystemApi.getMetadata(candidate);
                                if (probeRes?.data && !probeRes.data.error) {
                                    targetPath = candidate;
                                    break;
                                }
                            } catch {}
                        }
                    }
                } catch (e) {
                    console.warn('相对路径自动寻址失败:', e);
                }
            } else if (targetPath.startsWith('/') && !targetPath.substring(1).includes('/')) {
                const bareName = targetPath.substring(1);
                try {
                    const sourcesRes = await sourcesApi.getAll();
                    const allSources = sourcesRes.data || [];
                    for (const s of allSources) {
                        const sRoot = (s.path || s.Path || '').replace(/\\/g, '/').replace(/\/$/, '');
                        if (sRoot) {
                            const candidate = `${sRoot}/${bareName}`;
                            try {
                                const probeRes = await fileSystemApi.getMetadata(candidate);
                                if (probeRes?.data && !probeRes.data.error) {
                                    targetPath = candidate;
                                    break;
                                }
                            } catch {}
                        }
                    }
                } catch {}
            }

            stateMachine.abortPending();
            windowStrategy.reset();
            viewportSentinel.disarm();

            currentPath.value = targetPath;
            currentSource.value = (cleanSource && cleanSource !== targetPath) ? cleanSource : '';
            fileName.value = currentPath.value.split('/').pop() || '';
            highlightQuery.value = highlight || '';
            isRegexHighlight.value = Boolean(isRegex);
            targetLine.value = Math.max(1, parseInt(targetLineNum, 10) || 1);
            lineJumpInput.value = targetLine.value;

            loading.value = true;
            errorMessage.value = '';
            fileLines.value = [];
            rawContent.value = '';
            renderedHtml.value = '';
            headings.value = [];
            isStreamingWindow.value = false;
            lastLoadedHint.value = '';

            stateMachine.startLoad(currentPath.value, targetLine.value, highlightQuery.value);

            try {
                // 若 source 为源名称而非目录路径，则不作为沙箱前缀向下传递，避免路径校验越权假阳性
                const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';

                // 1. 获取文件大纲与元数据 (微秒级 O(1) 内存流式)
                const metaRes = await fileSystemApi.getMetadata(currentPath.value, effectiveSourcePath);
                const meta = metaRes.data;
                totalLines.value = meta?.totalLines || 0;
                fileSizeBytes.value = meta?.sizeBytes || 0;
                isMarkdownFile.value = Boolean(meta?.isMarkdown);
                headings.value = meta?.headings || [];

                // 1.5 二进制文件直接切换 BINARY 视图（避免额外调用 readText 触发 400）
                if (meta?.isBinary) {
                    viewerMode.value = ViewerMode.BINARY;
                    stateMachine.setReady(0);
                    const parentDir = currentPath.value.substring(0, currentPath.value.lastIndexOf('/'));
                    if (parentDir) {
                        loadSiblingFiles(parentDir);
                    }
                    return;
                }

                // 2. 决策阅读层级 (分级自适应双轨策略)
                const tier = ReaderStrategyFactory.resolveTier(fileSizeBytes.value, totalLines.value);
                streamingTier.value = tier;

                if (tier === ReaderTier.STREAMING) {
                    // 大文件：自动进入流式滑动窗口模式，杜绝全量加载撞墙
                    isStreamingWindow.value = true;
                    await loadStreamingWindow(targetLine.value, true);
                } else {
                    // 小文件：全量加载模式，保留即时 Markdown 富文本与完整行数组
                    viewerMode.value = ReaderStrategyFactory.resolveMode(currentPath.value, meta?.isBinary);

                    if (fileSizeBytes.value === 0 && totalLines.value === 0) {
                        fileLines.value = [];
                        rawContent.value = '';
                        renderedHtml.value = '';
                        stateMachine.setReady(0);
                    } else {
                        try {
                            const textRes = await fileSystemApi.readText(currentPath.value, effectiveSourcePath);
                            const content = textRes.data?.content || '';
                            rawContent.value = content;

                            if (content.length === 0 && fileSizeBytes.value === 0) {
                                totalLines.value = 0;
                                fileLines.value = [];
                            } else {
                                const rawSplit = content.split(/\r?\n/);
                                totalLines.value = rawSplit.length;
                                fileLines.value = rawSplit.map((text, idx) => ({
                                    line: idx + 1,
                                    text: text
                                }));
                            }

                            // Markdown 模式富文本编译（注入源码行号锚点，支持精确跳转与 TOC 联动）
                            if (isMarkdownFile.value && marked) {
                                try {
                                    renderedHtml.value = ReaderSearchEngine.renderMarkdownWithLineAnchors(marked, content);
                                } catch (e) {
                                    console.warn('Markdown 解析失败，降级为源码模式:', e);
                                    viewerMode.value = ViewerMode.CODE;
                                }
                            }

                            stateMachine.setReady(totalLines.value);
                            await nextTick();
                            attachViewportSentinel();
                            await scrollToTargetLine(targetLine.value, true);
                        } catch (readErr) {
                            // 自适应防御兜底：若后端触发 isTooLarge 拦截，透明降级至大文件流式窗口，杜绝红字报错
                            if (readErr.response?.data?.isTooLarge) {
                                console.info('检测到文件超过全量读取限制，透明降级为大文件流式阅读');
                                isStreamingWindow.value = true;
                                await loadStreamingWindow(targetLine.value, true);
                            } else {
                                throw readErr;
                            }
                        }
                    }
                }

                // 异步获取所在目录的同级文件列表
                const parentDir = currentPath.value.substring(0, currentPath.value.lastIndexOf('/'));
                if (parentDir) {
                    loadSiblingFiles(parentDir);
                }
            } catch (err) {
                console.error('加载文件失败:', err);
                const msg = err.response?.data?.error || err.message || '加载文档内容失败';
                errorMessage.value = msg;
                stateMachine.setError(msg);
            } finally {
                loading.value = false;
            }
        };

        const handleGoBack = () => {
            if (window.history.length > 1) {
                router.back();
            } else {
                router.push({ name: 'FileSearch' });
            }
        };

        const handleDownload = () => {
            if (!currentPath.value) return;
            const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
            const url = fileSystemApi.getDownloadUrl(currentPath.value, effectiveSourcePath);
            window.open(url, '_blank');
        };

        const parseIsRegex = (q) => q?.isRegex === '1' || q?.isRegex === 'true' || q?.isRegex === true;

        // 监听路由参数变化
        watch(() => route.query, (newQuery) => {
            if (route.name === 'Reader' && newQuery?.path) {
                loadFile(newQuery.path, newQuery.source || '', newQuery.line || 1, newQuery.highlight || '', parseIsRegex(newQuery));
            }
        }, { immediate: true });

        // 键盘快捷键监听：F11 / Ctrl+F / ESC
        const handleKeyDown = (e) => {
            if (e.key === 'Escape') {
                if (findWidgetVisible.value) {
                    findWidgetVisible.value = false;
                    e.preventDefault();
                } else if (isZenMode.value) {
                    isZenMode.value = false;
                    e.preventDefault();
                }
            } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
                e.preventDefault();
                toggleFindWidget();
            }
        };

        onMounted(() => {
            window.addEventListener('keydown', handleKeyDown);
            document.addEventListener('fullscreenchange', handleFullscreenChange);
            if (route.query?.path) {
                loadFile(route.query.path, route.query.source || '', route.query.line || 1, route.query.highlight || '', parseIsRegex(route.query));
            }
        });

        onActivated(() => {
            window.addEventListener('keydown', handleKeyDown);
            document.addEventListener('fullscreenchange', handleFullscreenChange);
            if (route.query?.path && route.query.path !== currentPath.value) {
                loadFile(route.query.path, route.query.source || '', route.query.line || 1, route.query.highlight || '', parseIsRegex(route.query));
            } else {
                nextTick(() => attachViewportSentinel());
            }
        });

        onUnmounted(() => {
            window.removeEventListener('keydown', handleKeyDown);
            document.removeEventListener('fullscreenchange', handleFullscreenChange);
            stateMachine.abortPending();
            viewportSentinel.destroy();
        });

        const __returned__ = {
            themeVars, wrapLines, isMobile, lineTextStyle, lineGutterBaseStyle, lineRowBaseStyle, getHighlightSegments, getLineSegments,
            virtualListRef, markdownContainerRef, currentPath, currentSource, fileName, totalLines, fileSizeBytes,
            isMarkdownFile, viewerMode, targetLine, highlightQuery, isRegexHighlight, lineJumpInput,
            isLinePulsing, loading, errorMessage, fileLines, rawContent, renderedHtml,
            headings, siblingFiles, sidebarTab, sidebarCollapsed, mobileDrawerVisible, breadcrumbParts,
            formatBytes, scrollToTargetLine, handleJumpInputSubmit, handleTOCClick,
            handleSelectSibling, loadFile, handleGoBack, handleDownload,
            isStreamingWindow, windowStartLine, windowEndLine, loadingMore,
            loadMoreDirection, handleLoadMore, handleVirtualScroll,
            autoLoadEnabled, lastLoadedHint,
            isZenMode, isOsFullscreen, toggleZenMode, toggleOsFullscreen,
            findWidgetVisible, toggleFindWidget, findQuery, findIsRegex, findHits, activeHitIndex,
            executeFindSearch, handleFindNext, handleFindPrev, handleFindClose,
            globalSearching, handleGlobalStreamingSearch,
            semanticQuery, semanticSearching, semanticHits, handleSemanticSearch, handleSemanticHitClick,
            nerEnabled, nerLoading, knownEntities, searchEntityInDocument, openEntityInGraph,
            readerFontSize, adjustFontSize,
            get BookOutline() { return BookOutline; },
            get FolderOutline() { return FolderOutline; },
            get RefreshOutline() { return RefreshOutline; },
            get DocumentTextOutline() { return DocumentTextOutline; },
            get CloseOutline() { return CloseOutline; },
            get OpenOutline() { return OpenOutline; },
            get ArrowDownOutline() { return ArrowDownOutline; },
            get SearchOutline() { return SearchOutline; }
        };
        return __returned__;
    }
});

component.template = `
  <div
    :role="isZenMode ? 'dialog' : undefined"
    :aria-modal="isZenMode ? 'true' : undefined"
    :aria-label="isZenMode ? '沉浸阅读模式' : undefined"
    :style="{
      display: 'flex',
      flexDirection: 'column',
      height: isZenMode ? '100vh' : 'calc(100dvh - 100px)',
      gap: isZenMode ? '4px' : '12px',
      position: isZenMode ? 'fixed' : 'relative',
      inset: isZenMode ? '0' : 'auto',
      zIndex: isZenMode ? 1999 : 'auto',
      background: themeVars.bodyColor,
      padding: isZenMode ? '8px 12px' : '0'
    }"
  >
    <!-- 顶部工作台操作与状态栏 -->
    <n-card size="small" style="flex-shrink: 0">
      <div style="display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 8px">
        <!-- 导航路径与返回 -->
        <n-space align="center" :size="12">
          <n-button size="small" secondary @click="handleGoBack">
            ← 返回
          </n-button>
          <n-icon :component="DocumentTextOutline" size="20" color="#18a058" />
          <n-text strong style="font-size: 15px">{{ fileName || '文本阅读器' }}</n-text>
          <n-tag v-if="currentSource" size="small" type="info" :bordered="false">{{ currentSource }}</n-tag>
          <n-tag size="small" round>{{ totalLines }} 行</n-tag>
          <n-tag size="small" :bordered="false">{{ formatBytes(fileSizeBytes) }}</n-tag>
          <n-tag v-if="isStreamingWindow" size="small" type="warning" round>大文件流式模式</n-tag>
        </n-space>

        <!-- 行定位控制与视图切换 -->
        <n-space align="center" :size="8">
          <!-- 搜索浮窗切换 -->
          <n-button size="small" :type="findWidgetVisible ? 'primary' : 'default'" secondary @click="toggleFindWidget">
            <template #icon><n-icon :component="SearchOutline" /></template>
            搜索
          </n-button>

          <!-- 行号快速跳转 -->
          <n-space align="center" :size="4">
            <n-text depth="3" style="font-size: 13px">跳转行:</n-text>
            <n-input-number
              v-model:value="lineJumpInput"
              :min="1"
              :max="totalLines || 1"
              size="small"
              style="width: 84px"
              @keydown.enter="handleJumpInputSubmit"
            />
            <n-button size="small" type="primary" secondary @click="handleJumpInputSubmit">
              前往
            </n-button>
          </n-space>

          <!-- 实体标注开关 -->
          <n-tooltip trigger="hover">
            <template #trigger>
              <n-switch v-model:value="nerEnabled" size="small">
                <template #checked>实体标注</template>
                <template #unchecked>实体标注</template>
              </n-switch>
            </template>
            开启知识图谱实体名词（人名、地名、概念）智能高亮与关联卡片
          </n-tooltip>

          <!-- 字号调节 (书籍/文本阅读舒适度) -->
          <n-space v-if="viewerMode === 'code' || viewerMode === 'text'" align="center" :size="2">
            <n-button size="tiny" secondary @click="adjustFontSize(-1)" :disabled="readerFontSize <= 12">A-</n-button>
            <n-button size="tiny" secondary @click="adjustFontSize(1)" :disabled="readerFontSize >= 22">A+</n-button>
          </n-space>

          <!-- 自动换行切换 -->
          <n-space align="center" :size="4">
            <n-switch v-model:value="wrapLines" size="small">
              <template #checked>折行</template>
              <template #unchecked>不折行</template>
            </n-switch>
          </n-space>

          <!-- 模式切换: 代码源码 / Markdown 富文本 (流式模式下锁定为源码视图) -->
          <n-radio-group v-if="isMarkdownFile && !isStreamingWindow" v-model:value="viewerMode" size="small">
            <n-radio-button value="code" label="源码" />
            <n-radio-button value="markdown" label="渲染" />
          </n-radio-group>

          <!-- 沉浸全屏模式与系统全屏切换 -->
          <n-button size="small" :type="isZenMode ? 'warning' : 'default'" secondary @click="toggleZenMode">
            {{ isZenMode ? '退出沉浸' : '沉浸全屏' }}
          </n-button>
          <n-button v-if="isZenMode" size="small" :type="isOsFullscreen ? 'info' : 'default'" secondary @click="toggleOsFullscreen">
            {{ isOsFullscreen ? '退出系统全屏' : '系统全屏' }}
          </n-button>

          <!-- 侧边栏折叠/展开或移动端抽屉唤起 -->
          <n-button v-if="!isMobile" size="small" secondary @click="sidebarCollapsed = !sidebarCollapsed">
            {{ sidebarCollapsed ? '展开目录' : '收起目录' }}
          </n-button>
          <n-button v-else size="small" type="primary" secondary @click="mobileDrawerVisible = true">
            大纲/检索
          </n-button>

          <!-- 下载文件 -->
          <n-button size="small" text @click="handleDownload" :disabled="!currentPath">
            <template #icon><n-icon :component="OpenOutline" /></template>
            下载
          </n-button>
        </n-space>
      </div>
    </n-card>

    <!-- 浮动搜索栏 (Find Widget) -->
    <div
      v-if="findWidgetVisible"
      :style="{
        display: 'flex',
        alignItems: 'center',
        gap: '8px',
        padding: '6px 14px',
        background: themeVars.cardColor,
        border: '1px solid ' + themeVars.borderColor,
        borderRadius: '6px',
        boxShadow: '0 4px 12px rgba(0,0,0,0.12)',
        flexShrink: 0
      }"
    >
      <n-icon :component="SearchOutline" size="18" color="#18a058" />
      <n-input
        v-model:value="findQuery"
        placeholder="输入关键字搜索... (回车查找下一个)"
        size="small"
        clearable
        style="width: 240px"
        @keydown.enter="handleFindNext"
        @update:value="executeFindSearch"
      />
      <n-switch v-model:value="findIsRegex" size="small" @update:value="executeFindSearch">
        <template #checked>正则</template>
        <template #unchecked>正则</template>
      </n-switch>
      <n-text depth="3" style="font-size: 12px; min-width: 60px">
        {{ findHits.length > 0 ? (activeHitIndex + 1) + ' / ' + findHits.length : (findQuery ? '无结果' : '') }}
      </n-text>
      <n-button size="tiny" secondary :disabled="findHits.length === 0" @click="handleFindPrev">
        ↑ 上一个
      </n-button>
      <n-button size="tiny" secondary :disabled="findHits.length === 0" @click="handleFindNext">
        ↓ 下一个
      </n-button>
      <n-button
        v-if="isStreamingWindow"
        size="tiny"
        type="info"
        secondary
        :loading="globalSearching"
        :disabled="!findQuery.trim()"
        @click="handleGlobalStreamingSearch"
      >
        搜全文
      </n-button>
      <n-button size="tiny" text @click="handleFindClose">
        <template #icon><n-icon :component="CloseOutline" /></template>
      </n-button>
    </div>

    <!-- 错误提示 -->
    <n-alert v-if="errorMessage && !loading" type="error" title="读取文件出错">
      {{ errorMessage }}
    </n-alert>

    <!-- 主工作区：左侧大纲/同级目录/语义检索 + 右侧虚拟滚动正文 -->
    <div :style="{ display: 'flex', flexDirection: 'row', flex: 1, minHeight: 0, gap: '12px' }">
      <!-- 桌面端左侧边栏 (目录大纲与同级文件与语义检索) -->
      <n-card
        v-if="!sidebarCollapsed && !isMobile"
        size="small"
        :style="{
          width: '300px',
          flexShrink: 0,
          display: 'flex',
          flexDirection: 'column',
          overflow: 'hidden'
        }"
        content-style="padding: 8px; display: flex; flex-direction: column; height: 100%"
      >
        <n-tabs v-model:value="sidebarTab" size="small" justify-content="space-evenly">
          <n-tab-pane name="toc" tab="大纲 (TOC)">
            <div style="overflow-y: auto; height: calc(100dvh - 240px); padding-right: 4px">
              <n-empty v-if="headings.length === 0" description="本文档无层级大纲" size="small" style="margin-top: 30px" />
              <div v-else style="display: flex; flex-direction: column; gap: 4px">
                <div
                  v-for="(h, idx) in headings"
                  :key="idx"
                  :style="{
                    padding: '4px 8px',
                    paddingLeft: Math.min(28, (h.level - 1) * 12 + 6) + 'px',
                    borderRadius: '4px',
                    cursor: 'pointer',
                    fontSize: '12px',
                    whiteSpace: 'nowrap',
                    overflow: 'hidden',
                    textOverflow: 'ellipsis',
                    background: targetLine >= h.lineNumber ? 'rgba(24, 160, 88, 0.08)' : 'transparent',
                    color: targetLine >= h.lineNumber ? '#18a058' : 'inherit'
                  }"
                  @click="handleTOCClick(h)"
                  :title="h.title + ' (第 ' + h.lineNumber + ' 行)'"
                >
                  <span style="opacity: 0.6; font-size: 11px; margin-right: 4px">L{{ h.lineNumber }}</span>
                  <span>{{ h.title }}</span>
                </div>
              </div>
            </div>
          </n-tab-pane>

          <n-tab-pane name="files" tab="同级文件">
            <div style="overflow-y: auto; height: calc(100dvh - 240px); padding-right: 4px">
              <n-empty v-if="siblingFiles.length === 0" description="未发现同级文件" size="small" style="margin-top: 30px" />
              <div v-else style="display: flex; flex-direction: column; gap: 4px">
                <div
                  v-for="sFile in siblingFiles"
                  :key="sFile.path"
                  :style="{
                    padding: '6px 8px',
                    borderRadius: '4px',
                    cursor: 'pointer',
                    fontSize: '12px',
                    whiteSpace: 'nowrap',
                    overflow: 'hidden',
                    textOverflow: 'ellipsis',
                    background: sFile.path === currentPath ? 'rgba(32, 128, 240, 0.1)' : 'transparent',
                    color: sFile.path === currentPath ? '#2080f0' : 'inherit'
                  }"
                  @click="handleSelectSibling(sFile)"
                  :title="sFile.name"
                >
                  📄 {{ sFile.name }}
                </div>
              </div>
            </div>
          </n-tab-pane>

          <n-tab-pane name="semantic" tab="语义定位">
            <div style="display: flex; flex-direction: column; gap: 8px; height: calc(100dvh - 240px); overflow-y: auto; padding-right: 4px">
              <n-input
                v-model:value="semanticQuery"
                placeholder="输入语义问题检索段落..."
                size="small"
                @keydown.enter="handleSemanticSearch"
              >
                <template #suffix>
                  <n-button size="tiny" text :loading="semanticSearching" @click="handleSemanticSearch">
                    检索
                  </n-button>
                </template>
              </n-input>
              <div v-if="semanticSearching" style="display: flex; justify-content: center; padding: 20px 0">
                <n-spin size="small" />
              </div>
              <div v-else-if="semanticHits.length === 0" style="margin-top: 20px">
                <n-empty description="输入问题检索当前文件相关切片" size="small" />
              </div>
              <div v-else style="display: flex; flex-direction: column; gap: 6px">
                <div
                  v-for="(hit, sIdx) in semanticHits"
                  :key="sIdx"
                  style="border: 1px solid rgba(128,128,128,0.2); border-radius: 4px; padding: 8px; cursor: pointer"
                  :style="{ background: targetLine >= hit.startLine && targetLine <= hit.endLine ? 'rgba(24, 160, 88, 0.08)' : 'transparent' }"
                  @click="handleSemanticHitClick(hit)"
                >
                  <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                    <n-tag size="tiny" type="success">第 {{ hit.startLine }} ~ {{ hit.endLine }} 行</n-tag>
                    <n-space align="center" :size="4">
                      <n-tag v-if="hit.sourceLabel" size="tiny" type="info" :bordered="false">{{ hit.sourceLabel }}</n-tag>
                      <n-tag v-if="hit.score" size="tiny" :bordered="false">{{ (hit.score * 100).toFixed(0) }}%</n-tag>
                    </n-space>
                  </div>
                  <div style="font-size: 12px; line-height: 1.4; color: inherit; opacity: 0.85; max-height: 52px; overflow: hidden; text-overflow: ellipsis; flex-shrink: 0">
                    {{ hit.text }}
                  </div>
                </div>
              </div>
            </div>
          </n-tab-pane>
        </n-tabs>
      </n-card>

      <!-- 移动端抽屉 (Mobile Drawer) -->
      <n-drawer v-model:show="mobileDrawerVisible" placement="right" width="85%">
        <n-drawer-content title="文档目录与检索" closable>
          <n-tabs v-model:value="sidebarTab" size="small" justify-content="space-evenly">
            <n-tab-pane name="toc" tab="大纲 (TOC)">
              <div style="overflow-y: auto; height: 100%; padding-right: 4px">
                <n-empty v-if="headings.length === 0" description="本文档无层级大纲" size="small" />
                <div v-else style="display: flex; flex-direction: column; gap: 4px">
                  <div
                    v-for="(h, idx) in headings"
                    :key="idx"
                    style="padding: 8px; border-radius: 4px; cursor: pointer; font-size: 13px"
                    @click="handleTOCClick(h); mobileDrawerVisible = false"
                  >
                    <span style="opacity: 0.6; font-size: 12px; margin-right: 6px">L{{ h.lineNumber }}</span>
                    <span>{{ h.title }}</span>
                  </div>
                </div>
              </div>
            </n-tab-pane>
            <n-tab-pane name="files" tab="同级文件">
              <div style="overflow-y: auto; height: 100%; padding-right: 4px">
                <n-empty v-if="siblingFiles.length === 0" description="未发现同级文件" size="small" />
                <div v-else style="display: flex; flex-direction: column; gap: 6px">
                  <div
                    v-for="sFile in siblingFiles"
                    :key="sFile.path"
                    style="padding: 8px; border-radius: 4px; cursor: pointer; font-size: 13px"
                    @click="handleSelectSibling(sFile); mobileDrawerVisible = false"
                  >
                    📄 {{ sFile.name }}
                  </div>
                </div>
              </div>
            </n-tab-pane>
            <n-tab-pane name="semantic" tab="语义定位">
              <div style="display: flex; flex-direction: column; gap: 8px; height: 100%">
                <n-input
                  v-model:value="semanticQuery"
                  placeholder="输入语义问题检索段落..."
                  size="small"
                  @keydown.enter="handleSemanticSearch"
                >
                  <template #suffix>
                    <n-button size="tiny" text :loading="semanticSearching" @click="handleSemanticSearch">
                      检索
                    </n-button>
                  </template>
                </n-input>
                <div v-if="semanticSearching" style="display: flex; justify-content: center; padding: 20px 0">
                  <n-spin size="small" />
                </div>
                <div v-else-if="semanticHits.length === 0" style="margin-top: 20px">
                  <n-empty description="输入问题检索当前文件相关切片" size="small" />
                </div>
                <div v-else style="display: flex; flex-direction: column; gap: 6px">
                  <div
                    v-for="(hit, sIdx) in semanticHits"
                    :key="sIdx"
                    style="border: 1px solid rgba(128,128,128,0.2); border-radius: 4px; padding: 8px; cursor: pointer"
                    @click="handleSemanticHitClick(hit)"
                  >
                    <div style="display: flex; justify-content: space-between; align-items: center; margin-bottom: 4px">
                      <n-tag size="tiny" type="success">第 {{ hit.startLine }} ~ {{ hit.endLine }} 行</n-tag>
                    </div>
                    <div style="font-size: 12px; line-height: 1.4; opacity: 0.85">
                      {{ hit.text }}
                    </div>
                  </div>
                </div>
              </div>
            </n-tab-pane>
          </n-tabs>
        </n-drawer-content>
      </n-drawer>

      <!-- 右侧正文视口 -->
      <n-card
        size="small"
        style="flex: 1; min-width: 0; min-height: 0; display: flex; flex-direction: column; overflow: hidden"
        content-style="padding: 0; height: 100%; display: flex; flex-direction: column; overflow: hidden"
      >
        <!--
          高度链关键修复：n-spin 内容层默认没有确定高度，会导致内部
          height:100% 逐级退化为 auto，使 .v-vl 虚拟列表退化为全量渲染
          且 scrollTo 的最小滚动判定「目标已可见」而跳过滚动。
        -->
        <n-spin
          :show="loading"
          style="height: 100%"
          content-style="height: 100%; display: flex; flex-direction: column; min-height: 0"
        >
          <!-- 大文件流式窗口动态工具栏 -->
          <div
            v-if="isStreamingWindow"
            style="background: rgba(32, 128, 240, 0.08); border-bottom: 1px solid rgba(32, 128, 240, 0.2); padding: 6px 14px; display: flex; align-items: center; justify-content: space-between; font-size: 12px; flex-shrink: 0;"
          >
            <n-space align="center" :size="8">
              <n-tag size="small" type="info" round>流式窗口</n-tag>
              <n-text depth="2">
                已载入第 <b>{{ windowStartLine }}</b> ~ <b>{{ windowEndLine }}</b> 行（共 {{ totalLines }} 行 / {{ formatBytes(fileSizeBytes) }}）
              </n-text>
              <n-tag v-if="lastLoadedHint" size="tiny" type="success" :bordered="false">
                最近载入 {{ lastLoadedHint }}
              </n-tag>
              <n-tag v-if="isMarkdownFile" size="tiny" type="warning" :bordered="false">
                源码模式 (已禁用全局富文本以防卡死)
              </n-tag>
            </n-space>
            <n-space align="center" :size="8">
              <n-text depth="3" style="font-size: 12px">自动续读</n-text>
              <n-switch v-model:value="autoLoadEnabled" size="small" />
              <n-button
                size="tiny"
                secondary
                :disabled="windowStartLine <= 1 || loadingMore"
                :loading="loadingMore && loadMoreDirection === 'prev'"
                @click="handleLoadMore('prev')"
              >
                ↑ 向上扩充 500 行
              </n-button>
              <n-button
                size="tiny"
                secondary
                :disabled="windowEndLine >= totalLines || loadingMore"
                :loading="loadingMore && loadMoreDirection === 'next'"
                @click="handleLoadMore('next')"
              >
                ↓ 向下扩充 500 行
              </n-button>
            </n-space>
          </div>

          <!-- 空状态 -->
          <div v-if="!currentPath && !loading" style="display: flex; align-items: center; justify-content: center; height: 100%">
            <n-empty description="请从文本搜索或文件源管理选择文件阅读" />
          </div>

          <!-- 代码与纯文本统一基线模式 (基于 NVirtualList 虚拟滚动，极速无卡顿，主题自适应) -->
          <div
            v-else-if="viewerMode === 'code' || viewerMode === 'text'"
            style="flex: 1 1 auto; min-height: 0; width: 100%; overflow: hidden"
            :style="{
              background: themeVars.cardColor,
              color: themeVars.textColorBase,
              fontFamily: viewerMode === 'code' ? 'Cascadia Code, Consolas, Monaco, monospace' : 'inherit'
            }"
          >
            <div v-if="fileLines.length === 0 && !loading && !errorMessage" style="display: flex; align-items: center; justify-content: center; height: 100%">
              <n-empty description="该文件暂无文本内容（0 字节）" />
            </div>
            <n-virtual-list
              v-else
              ref="virtualListRef"
              style="height: 100%; max-height: 100%"
              :items="fileLines"
              :item-size="28"
              :item-resizable="true"
              key-field="line"
              :on-scroll="handleVirtualScroll"
            >
              <template #default="{ item }">
                <div
                  :id="'line-' + item.line"
                  :style="[lineRowBaseStyle, {
                    minHeight: '26px',
                    height: 'auto',
                    lineHeight: viewerMode === 'text' ? '1.8' : '1.6',
                    fontSize: readerFontSize + 'px',
                    background: item.line === targetLine && isLinePulsing
                      ? 'rgba(255, 220, 40, 0.35)'
                      : (item.line === targetLine ? 'rgba(24, 160, 88, 0.12)' : 'transparent'),
                    borderLeft: item.line === targetLine ? '3px solid #f0a020' : '3px solid transparent',
                    transition: 'background 0.3s ease'
                  }]"
                >
                  <!-- 行号装订线 -->
                  <div
                    :style="[lineGutterBaseStyle, {
                      width: '56px',
                      textAlign: 'right',
                      paddingRight: '14px',
                      color: themeVars.textColor3,
                      userSelect: 'none',
                      fontSize: '12px',
                      background: 'rgba(128, 128, 128, 0.08)',
                      alignSelf: 'stretch'
                    }]"
                  >
                    {{ item.line }}
                  </div>

                  <!-- 行代码/文本内容（支持安全高亮片段与实体标注） -->
                  <div
                    :style="[lineTextStyle, {
                      padding: '2px 14px',
                      color: themeVars.textColorBase
                    }]"
                  >
                    <template v-for="(seg, sIdx) in getLineSegments(item.text)" :key="sIdx">
                      <!-- 搜索关键字命中 -->
                      <mark
                        v-if="seg.isKeyword"
                        style="background: rgba(250, 173, 20, 0.38); color: inherit; border-radius: 2px; padding: 0 1px"
                      >{{ seg.text }}</mark>
                      <!-- 实体标注识别 (按人名/地名/机构/术语着色 + 快捷联动卡片) -->
                      <n-popover v-else-if="seg.entity" trigger="hover" placement="top">
                        <template #trigger>
                          <span
                            :style="{
                              borderBottom: '2px dashed ' + (seg.entity.meta?.color || '#18a058'),
                              background: seg.entity.meta?.bg || 'rgba(24, 160, 88, 0.08)',
                              borderRadius: '2px',
                              padding: '0 2px',
                              cursor: 'pointer'
                            }"
                          >{{ seg.text }}</span>
                        </template>
                        <div style="font-size: 12px; max-width: 240px">
                          <div style="display: flex; align-items: center; gap: 6px; margin-bottom: 4px">
                            <n-tag size="tiny" :type="seg.entity.meta?.tagType || 'success'">{{ seg.entity.meta?.label || seg.entity.type || '实体' }}</n-tag>
                            <b>{{ seg.entity.name }}</b>
                          </div>
                          <div style="opacity: 0.8; margin-bottom: 8px">{{ seg.entity.description }}</div>
                          <div style="display: flex; gap: 6px">
                            <n-button size="tiny" secondary @click="searchEntityInDocument(seg.entity.name)">页内定位</n-button>
                            <n-button size="tiny" type="primary" secondary @click="openEntityInGraph(seg.entity.name)">图谱查看</n-button>
                          </div>
                        </div>
                      </n-popover>
                      <!-- 常规文本 -->
                      <span v-else>{{ seg.text }}</span>
                    </template>
                  </div>
                </div>
              </template>
            </n-virtual-list>
          </div>

          <!-- Markdown 富文本渲染模式 -->
          <div
            v-else-if="viewerMode === 'markdown'"
            ref="markdownContainerRef"
            :style="{
              flex: '1 1 auto',
              minHeight: 0,
              overflowY: 'auto',
              padding: '24px 36px',
              background: themeVars.cardColor,
              color: themeVars.textColorBase,
              lineHeight: 1.7
            }"
          >
            <div v-html="renderedHtml" class="markdown-preview-content"></div>
          </div>

          <!-- 二进制文件显式提示模式 -->
          <div
            v-else-if="viewerMode === 'binary'"
            style="display: flex; flex-direction: column; align-items: center; justify-content: center; height: 100%; gap: 12px; padding: 24px"
          >
            <n-empty description="检测到二进制文件，暂不支持纯文本在线预览" />
            <n-button size="small" type="primary" secondary @click="handleDownload" :disabled="!currentPath">
              下载原文件 ({{ formatBytes(fileSizeBytes) }})
            </n-button>
          </div>

          <!-- 防御性终极兜底：任何未知视图模式绝不静默空白 -->
          <div
            v-else
            style="display: flex; flex-direction: column; align-items: center; justify-content: center; height: 100%; gap: 12px; padding: 24px"
          >
            <n-alert type="warning" title="未识别的阅读视图模式">
              当前视图模式（{{ viewerMode || 'unknown' }}）暂不支持直接渲染，请下载后查看。
            </n-alert>
            <n-button size="small" secondary @click="handleDownload" :disabled="!currentPath">
              下载文件
            </n-button>
          </div>
        </n-spin>
      </n-card>
    </div>

    <!-- 沉浸模式右下角浮动退出胶囊（方便单手/移动端退出） -->
    <div
      v-if="isZenMode"
      style="position: fixed; right: 20px; bottom: 20px; z-index: 2010; display: flex; gap: 8px"
    >
      <n-button size="small" type="warning" round strong @click="toggleZenMode" style="box-shadow: 0 4px 14px rgba(0,0,0,0.25)">
        退出沉浸 (ESC)
      </n-button>
    </div>
  </div>
`;

export default component;
