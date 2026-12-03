import { defineComponent as _defineComponent, ref, shallowRef, computed, watch, onMounted, onActivated, onDeactivated, onUnmounted, nextTick } from 'vue';
import { useRouter, useRoute } from 'vue-router';
import {
    useMessage, useThemeVars, NSpace, NCard, NInput, NInputNumber, NButton, NIcon, NTag, NText,
    NRadioGroup, NRadioButton, NSpin, NAlert, NEmpty, NTooltip, NBreadcrumb,
    NBreadcrumbItem, NTabs, NTabPane, NVirtualList, NSwitch, NDrawer, NDrawerContent, NPopover, NTree, NSelect
} from 'naive-ui';
import {
    BookOutline, FolderOutline, RefreshOutline, DocumentTextOutline,
    CloseOutline, OpenOutline, ArrowDownOutline, SearchOutline
} from '@vicons/ionicons5';
import { marked } from 'marked';
import { documentReaderApi, fileSystemApi, sourcesApi, graphApi, knowledgeBaseSearchApi, bm25IndexApi, nerCurationApi } from '/app/api/index.js';
import { ReaderStateMachine, ReaderState } from '/app/services/reader/ReaderStateMachine.js';
import { EntityHoverService } from '/app/services/reader/EntityHoverService.js';
import { ReaderTier, ReaderStrategyFactory, ViewerMode, TIER_LIMITS } from '/app/services/reader/ReaderViewerStrategy.js';
import { VirtualListAdapter } from '/app/services/reader/VirtualListAdapter.js';
import { ReaderViewportSentinel } from '/app/services/reader/ReaderViewportSentinel.js';
import { TocSyncGuard, captureMarkdownAnchor } from '/app/services/reader/TocSyncGuard.js';
import { ReaderWindowStrategy } from '/app/services/reader/ReaderWindowStrategy.js';
import { resolveContinuationAction, shouldFocusNewChunk, shouldRestoreAnchor } from '/app/services/reader/ContinuationPolicy.js';
import { shouldPrefetch } from '/app/services/reader/PrefetchPolicy.js';
import {
    LayoutPreferenceKey, readLayoutPreference, writeLayoutPreference,
    readPreferenceValue, writePreferenceValue, saveReadingProgress, getReadingProgress
} from '/app/services/reader/LayoutPreference.js';
import {
    TextLayout, resolveLineStyle, resolveGutterStyle, resolveRowStyle,
    splitHighlightSegments, splitHighlightSegmentsWith, compileHighlightPattern,
    ReadingWidth, resolveReadingWidthStyle, ReadingTheme, READING_THEME_PRESETS, resolveReadingThemeStyle,
    ReadingFont, resolveReadingFontFamily
} from '/app/services/reader/TextLayoutStrategy.js';
import {
    ReflowMode, ReflowState, resolveReflowedLines, findReflowedLineIndex, isLineInItemRange
} from '/app/services/reader/TextReflowStrategy.js';
import { ReaderSearchEngine, EntityTypeLabels, resolveEntityMeta } from '/app/services/reader/ReaderSearchEngine.js';
import { createDictionaryMatcher, buildSegments } from '/app/services/reader/matching/DictionaryMatcher.js';
import { normalizeDictionaryEntries, mergeEntryWithSource } from '/app/services/reader/matching/DictionaryStore.js';
import { HighlightController } from '/app/services/reader/matching/HighlightController.js';
import { supportsHighlightApi } from '/app/services/reader/matching/HighlightRenderer.js';
import { DomMutationWatcher } from '/app/services/reader/matching/HighlightScheduler.js';
import { MatcherCache } from '/app/services/reader/matching/DictionaryStore.js';
import { WorkerMatcherClient } from '/app/services/reader/matching/WorkerMatcherClient.js';
import { resolvePagedTargetIndex } from '/app/services/reader/pagedLayoutUtils.js';
import {
    findHitIndexByNumber,
    findNearestHitIndexByLine,
    computeTocHitHeatmap,
    shouldAutoSyncCursor
} from '/app/services/reader/SearchNavigationEngine.js';
import { adaptSourcesToTreeRoots, adaptBrowseEntriesToChildren } from '/app/services/reader/SourceTreeAdapter.js';
import { resolveFindFileLabel } from '/app/services/reader/SourcePathResolver.js';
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
        const currentDocument = shallowRef(null);
        let documentLoad = null;
        const readCurrentRange = (path, start, end, sourcePath, config, encoding) => currentDocument.value
            ? documentReaderApi.readRange(currentDocument.value, start, end, encoding, config)
            : fileSystemApi.readRange(path, start, end, sourcePath, config, encoding);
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

        // 视图展示模式、换行（pre-wrap）、行号、版心、纸张主题与字体策略（全部跨会话持久化）
        const viewerMode = ref(ViewerMode.CODE);
        const wrapLines = ref(readLayoutPreference(LayoutPreferenceKey.READER_WRAP, true));
        watch(wrapLines, (value) => writeLayoutPreference(LayoutPreferenceKey.READER_WRAP, value));

        const showLineNumbers = ref(readLayoutPreference(LayoutPreferenceKey.READER_SHOW_LINES, true));
        watch(showLineNumbers, (value) => writeLayoutPreference(LayoutPreferenceKey.READER_SHOW_LINES, value));

        const readingWidth = ref(readPreferenceValue(LayoutPreferenceKey.READER_WIDTH, ReadingWidth.MEDIUM));
        watch(readingWidth, (value) => writePreferenceValue(LayoutPreferenceKey.READER_WIDTH, value));

        const readingTheme = ref(readPreferenceValue(LayoutPreferenceKey.READER_THEME, ReadingTheme.AUTO));
        watch(readingTheme, (value) => writePreferenceValue(LayoutPreferenceKey.READER_THEME, value));

        const readingFont = ref(readPreferenceValue(LayoutPreferenceKey.READER_FONT_FAMILY, ReadingFont.AUTO));
        watch(readingFont, (value) => writePreferenceValue(LayoutPreferenceKey.READER_FONT_FAMILY, value));

        const readerLineHeight = ref(readPreferenceValue(LayoutPreferenceKey.READER_LINE_HEIGHT, 1.8));
        watch(readerLineHeight, (value) => writePreferenceValue(LayoutPreferenceKey.READER_LINE_HEIGHT, value));

        const parsedWindowMax = Math.floor(Number(readPreferenceValue(
            LayoutPreferenceKey.READER_WINDOW_MAX_LINES,
            TIER_LIMITS.MAX_LOADED_LINES
        )));
        const windowMaxLines = ref(
            [1000, 2000, 4000, 8000].includes(parsedWindowMax)
                ? parsedWindowMax
                : TIER_LIMITS.MAX_LOADED_LINES
        );

        // 翻页模式（'scroll' 连续滚动 | 'paged' 仿真整屏翻页）
        const paginationMode = ref(
            readPreferenceValue(LayoutPreferenceKey.READER_PAGINATION_MODE, 'scroll') === 'paged' ? 'paged' : 'scroll'
        );
        watch(paginationMode, (value) => writePreferenceValue(LayoutPreferenceKey.READER_PAGINATION_MODE, value));
        const pagedOuterRef = ref(null);
        const pagedViewportRef = ref(null);
        const pagedInnerRef = ref(null);
        const pagedPageWidth = ref(680);
        const pagedGap = 32;
        const currentPageIndex = ref(0);
        const totalWindowPages = ref(1);
        const pageJumpInput = ref(1);
        const pageJumpPopoverShow = ref(false);
        const handlePageJumpSubmit = () => {
            const p = Math.floor(Number(pageJumpInput.value) || 1);
            const clamped = Math.min(Math.max(1, totalWindowPages.value || 1), Math.max(1, p));
            goToPage(clamped - 1, false);
            pageJumpPopoverShow.value = false;
        };

        const jumpToFirstPage = async () => {
            pageJumpPopoverShow.value = false;
            if (isStreamingWindow.value && windowStartLine.value > 1) {
                await scrollToTargetLine(1, false);
                return;
            }
            goToPage(0, false);
        };

        const jumpToLastPage = async () => {
            pageJumpPopoverShow.value = false;
            if (isStreamingWindow.value && windowEndLine.value < totalLines.value && totalLines.value > 0) {
                await scrollToTargetLine(totalLines.value, false);
                return;
            }
            goToPage(Math.max(0, (totalWindowPages.value || 1) - 1), false);
        };

        const readingWidthStyle = computed(() => resolveReadingWidthStyle(readingWidth.value));
        const readingThemeStyle = computed(() => resolveReadingThemeStyle(readingTheme.value, themeVars.value));
        const readingFontFamily = computed(() => resolveReadingFontFamily(readingFont.value, viewerMode.value));

        const reflowMode = ref(readPreferenceValue(LayoutPreferenceKey.READER_REFLOW_MODE, ReflowMode.AUTO));
        watch(reflowMode, (value) => writePreferenceValue(LayoutPreferenceKey.READER_REFLOW_MODE, value));
        const reflowResult = computed(() => resolveReflowedLines(fileLines.value, {
            mode: reflowMode.value,
            viewerMode: viewerMode.value
        }));
        const displayLines = computed(() => reflowResult.value.lines);
        const reflowState = computed(() => reflowResult.value.state);

        let pagedProgressTimer = null;
        let lastPageTurnAt = 0;

        const syncPagedProgress = () => {
            if (paginationMode.value !== 'paged' || !currentPath.value || loading.value || loadingMore.value) return;
            const totalPages = Math.max(1, totalWindowPages.value || 1);
            const ratio = totalPages > 1 ? Math.min(1, Math.max(0, currentPageIndex.value / (totalPages - 1))) : 0;
            const start = isStreamingWindow.value ? (windowStartLine.value || 1) : 1;
            const end = isStreamingWindow.value ? (windowEndLine.value || start) : (totalLines.value || 1);
            const clamped = Math.min(Math.max(1, totalLines.value || 1), Math.max(1, Math.round(start + ratio * Math.max(0, end - start))));
            if (clamped !== targetLine.value) {
                targetLine.value = clamped;
                lineJumpInput.value = clamped;
                saveReadingProgress(currentPath.value, clamped);
            }
        };

        const schedulePagedProgressSync = (immediate = false) => {
            if (pagedProgressTimer) {
                clearTimeout(pagedProgressTimer);
                pagedProgressTimer = null;
            }
            if (immediate) {
                syncPagedProgress();
                return;
            }
            pagedProgressTimer = setTimeout(() => {
                pagedProgressTimer = null;
                syncPagedProgress();
            }, 180);
        };

        const goToPage = (pageIdx, smooth = false) => {
            const total = Math.max(1, totalWindowPages.value || 1);
            const nextIdx = Math.min(total - 1, Math.max(0, pageIdx));
            currentPageIndex.value = nextIdx;
            pageJumpInput.value = nextIdx + 1;
            const vp = pagedViewportRef.value;
            if (vp) {
                const stride = Math.max(1, pagedPageWidth.value) + pagedGap;
                const targetLeft = nextIdx * stride;
                if (smooth) {
                    vp.scrollTo({ left: targetLeft, behavior: 'smooth' });
                } else {
                    vp.scrollLeft = targetLeft;
                }
            }
            schedulePagedProgressSync(false);
        };

        let pendingPagedAnchorLine = null;
        let pagedMeasureEpoch = 0;

        const measurePagedLayout = async ({ keepPageRatio = false, targetPage = null, targetLine: explicitTargetLine = null } = {}) => {
            if (paginationMode.value !== 'paged') return;
            const outer = pagedOuterRef.value;
            const vp = pagedViewportRef.value;
            const inner = pagedInnerRef.value;
            if (!outer || !vp || !inner) return;
            const epoch = ++pagedMeasureEpoch;
            const prevTotal = Math.max(1, totalWindowPages.value || 1);
            const prevRatio = prevTotal > 1 ? currentPageIndex.value / (prevTotal - 1) : 0;
            const horizPad = isMobile.value ? 28 : 72;
            const maxAllowed = Math.max(240, outer.clientWidth - horizPad);
            const prefMax = readingWidth.value === 'narrow' ? 680 : (readingWidth.value === 'medium' ? 840 : maxAllowed);
            const width = Math.max(240, Math.min(maxAllowed, prefMax));
            pagedPageWidth.value = width;
            await nextTick();
            if (epoch !== pagedMeasureEpoch || paginationMode.value !== 'paged') return;

            const stride = width + pagedGap;
            const measured = Math.max(1, Math.round((inner.scrollWidth + pagedGap) / stride));
            totalWindowPages.value = measured;

            const effectiveLine = explicitTargetLine ?? pendingPagedAnchorLine;
            let anchorOffsetLeft = null;
            if (effectiveLine != null) {
                const el = ReaderSearchEngine.findNearestMarkdownAnchor(inner, effectiveLine)
                    || inner.querySelector(`[data-line="${effectiveLine}"]`);
                if (el) {
                    anchorOffsetLeft = el.offsetLeft;
                    pendingPagedAnchorLine = null;
                }
            }

            const nextPage = resolvePagedTargetIndex({
                targetPage,
                anchorOffsetLeft,
                stride,
                measuredPages: measured,
                keepPageRatio,
                prevRatio,
                currentPageIndex: currentPageIndex.value
            });
            goToPage(nextPage, false);
        };

        const turnPage = async (delta) => {
            if (paginationMode.value !== 'paged' || loading.value || loadingMore.value) return;
            const now = Date.now();
            // 连续快速翻页时跳过平滑滚动动画，避免浏览器动画队列反复打断导致卡顿
            const smooth = (now - lastPageTurnAt) >= 320;
            lastPageTurnAt = now;
            if (delta > 0) {
                if (currentPageIndex.value < totalWindowPages.value - 1) {
                    goToPage(currentPageIndex.value + 1, smooth);
                } else if (isStreamingWindow.value && windowEndLine.value < totalLines.value) {
                    await handleLoadMore('next');
                } else {
                    message.info('已到最后一页');
                }
            } else if (delta < 0) {
                if (currentPageIndex.value > 0) {
                    goToPage(currentPageIndex.value - 1, smooth);
                } else if (isStreamingWindow.value && windowStartLine.value > 1) {
                    await handleLoadMore('prev');
                } else {
                    message.info('已是第一页');
                }
            }
        };

        let pagedSwipeState = null;
        let lastPagedSwipeAt = 0;
        let lastPagedWheelAt = 0;

        const handlePagedTouchStart = (e) => {
            if (paginationMode.value !== 'paged' || !e.touches || e.touches.length !== 1) return;
            const t = e.touches[0];
            const vp = pagedViewportRef.value;
            pagedSwipeState = {
                startX: t.clientX,
                startY: t.clientY,
                baseScrollLeft: vp ? vp.scrollLeft : 0,
                lockedAxis: null
            };
        };

        const handlePagedTouchMove = (e) => {
            if (!pagedSwipeState || !e.touches || e.touches.length !== 1) return;
            const t = e.touches[0];
            const dx = t.clientX - pagedSwipeState.startX;
            const dy = t.clientY - pagedSwipeState.startY;
            if (!pagedSwipeState.lockedAxis) {
                if (Math.abs(dx) < 10 && Math.abs(dy) < 10) return;
                pagedSwipeState.lockedAxis = Math.abs(dx) > Math.abs(dy) * 1.15 ? 'x' : 'y';
            }
            if (pagedSwipeState.lockedAxis === 'x') {
                e.preventDefault();
                const vp = pagedViewportRef.value;
                if (vp) {
                    vp.scrollLeft = Math.max(0, pagedSwipeState.baseScrollLeft - dx);
                }
            }
        };

        const handlePagedTouchEnd = (e) => {
            if (!pagedSwipeState) return;
            const state = pagedSwipeState;
            pagedSwipeState = null;
            if (state.lockedAxis !== 'x') return;
            const t = e.changedTouches?.[0];
            if (!t) return;
            const dx = t.clientX - state.startX;
            lastPagedSwipeAt = Date.now();
            if (Math.abs(dx) >= 42) {
                turnPage(dx < 0 ? 1 : -1);
            } else {
                goToPage(currentPageIndex.value, true);
            }
        };

        let pagedMouseDrag = null;
        const handlePagedMouseDown = (e) => {
            if (paginationMode.value !== 'paged' || e.button !== 0) return;
            if (e.target?.closest?.('button, a, input, [data-line]')) return;
            const vp = pagedViewportRef.value;
            pagedMouseDrag = {
                startX: e.clientX,
                baseScrollLeft: vp ? vp.scrollLeft : 0,
                moved: false
            };
        };

        const handlePagedMouseMove = (e) => {
            if (!pagedMouseDrag) return;
            const dx = e.clientX - pagedMouseDrag.startX;
            if (Math.abs(dx) > 8) pagedMouseDrag.moved = true;
            if (pagedMouseDrag.moved && pagedViewportRef.value) {
                pagedViewportRef.value.scrollLeft = Math.max(0, pagedMouseDrag.baseScrollLeft - dx);
            }
        };

        const handlePagedMouseUp = (e) => {
            if (!pagedMouseDrag) return;
            const drag = pagedMouseDrag;
            pagedMouseDrag = null;
            if (!drag.moved) return;
            lastPagedSwipeAt = Date.now();
            const dx = e.clientX - drag.startX;
            if (Math.abs(dx) >= 48) {
                turnPage(dx < 0 ? 1 : -1);
            } else {
                goToPage(currentPageIndex.value, true);
            }
        };

        const handlePagedWheel = (e) => {
            if (paginationMode.value !== 'paged') return;
            const absX = Math.abs(e.deltaX);
            const absY = Math.abs(e.deltaY);
            if (absX < 24 || absX <= absY * 1.1) return;
            const now = Date.now();
            if (now - lastPagedWheelAt < 280) return;
            lastPagedWheelAt = now;
            e.preventDefault();
            turnPage(e.deltaX > 0 ? 1 : -1);
        };

        const handlePagedClick = (e) => {
            if (Date.now() - lastPagedSwipeAt < 250) return;
            const sel = typeof window !== 'undefined' ? window.getSelection?.()?.toString() : '';
            if (sel && sel.length > 0) return;
            const entityEl = e.target?.closest?.('.reader-ner-entity');
            if (entityEl) {
                const entityName = entityEl.getAttribute('data-entity-name');
                if (entityName) {
                    searchEntityInDocument(entityName);
                    return;
                }
            }
            if (e.target?.closest?.('a, button, input, .n-popover, .reader-entity-hover-card')) {
                return;
            }
            const outer = pagedOuterRef.value;
            if (!outer) return;
            const rect = outer.getBoundingClientRect();
            const relX = (e.clientX - rect.left) / Math.max(1, rect.width);
            if (relX < 0.18) {
                turnPage(-1);
                return;
            }
            if (relX > 0.82) {
                turnPage(1);
                return;
            }
            const lineEl = e.target?.closest?.('[data-line]');
            if (lineEl) {
                const lineNum = Number(lineEl.getAttribute('data-line'));
                if (lineNum > 0) {
                    selectReaderLine(lineNum);
                    return;
                }
            }
            if (isZenMode.value && zenPillExpanded.value) {
                zenPillExpanded.value = false;
            }
        };

        const selectReaderLine = (lineNum) => {
            const sel = typeof window !== 'undefined' ? window.getSelection?.()?.toString() : '';
            if (sel && sel.length > 0) return;
            const parsed = Number(lineNum);
            if (!Number.isFinite(parsed) || parsed < 1) return;
            const clamped = Math.min(Math.max(1, totalLines.value || parsed), parsed);
            selectedLine.value = clamped;
            targetLine.value = clamped;
            lineJumpInput.value = clamped;
            if (currentPath.value) {
                saveReadingProgress(currentPath.value, clamped);
            }
        };

        const handleMarkdownClick = (e) => {
            if (isZenMode.value && zenPillExpanded.value) {
                zenPillExpanded.value = false;
            }
            const entityEl = e.target?.closest?.('.reader-ner-entity');
            if (entityEl) {
                const entityName = entityEl.getAttribute('data-entity-name');
                if (entityName) {
                    searchEntityInDocument(entityName);
                    return;
                }
            }
            const target = e.target?.closest?.('[data-line]');
            if (!target) return;
            const lineNum = Number(target.getAttribute('data-line'));
            if (lineNum > 0) {
                selectReaderLine(lineNum);
            }
        };

        const applyMarkdownActiveLineHighlight = () => {
            if (viewerMode.value !== ViewerMode.MARKDOWN) return;
            const containers = [markdownContainerRef.value, pagedInnerRef.value].filter(Boolean);
            for (const container of containers) {
                const prev = container.querySelectorAll('.reader-active-line');
                prev.forEach(node => node.classList.remove('reader-active-line'));
                if (selectedLine.value != null && selectedLine.value > 0) {
                    const el = ReaderSearchEngine.findNearestMarkdownAnchor(container, selectedLine.value);
                    if (el) {
                        el.classList.add('reader-active-line');
                    }
                }
            }
        };

        const lineTextStyle = computed(() => resolveLineStyle(
            wrapLines.value ? TextLayout.WRAP : TextLayout.NO_WRAP
        ));
        const lineGutterBaseStyle = resolveGutterStyle();
        const lineRowBaseStyle = resolveRowStyle();

        // 目标定位行与高亮词（selectedLine 仅在用户主动点击或显式跳转高亮时设置，翻页/滚动不自动选中）
        const targetLine = ref(1);
        const selectedLine = ref(null);
        const highlightQuery = ref('');
        const isRegexHighlight = ref(false);
        const lineJumpInput = ref(1);
        const isLinePulsing = ref(false);

        // 状态机状态
        const loading = ref(false);
        const errorMessage = ref('');

        // 数据载荷
        const fileLines = ref([]);
        const rawContent = ref('');
        const renderedHtml = ref('');
        const headings = ref([]);
        const siblingFiles = ref([]);

        const compileStreamingMarkdownIfNeeded = () => {
            if (!isStreamingWindow.value || !isMarkdownFile.value || viewerMode.value !== ViewerMode.MARKDOWN || !marked) return;
            try {
                const chunkText = fileLines.value.map(l => l.text).join('\n');
                renderedHtml.value = ReaderSearchEngine.renderMarkdownWithLineAnchors(marked, chunkText, windowStartLine.value);
            } catch (e) {
                console.warn('流式窗口局部 Markdown 编译失败:', e);
            }
        };
        watch([viewerMode, () => fileLines.value], () => {
            compileStreamingMarkdownIfNeeded();
        });
        watch(viewerMode, () => {
            nextTick(() => attachViewportSentinel());
        });

        // 源管理聚合目录树（按需懒加载 + 物理路径去重 + 穿透查找）
        const sourceTreeData = ref([]);
        const sourceTreeLoading = ref(false);
        const sourceTreeError = ref('');
        const sourceTreeFilterQuery = ref('');
        const sourceTreeExpandedKeys = ref([]);
        const sourceTreeFindResults = ref([]);
        const sourceTreeFindLoading = ref(false);
        const sourceTreeLoadedCache = new Map();

        const loadSourceTreeRoots = async (forceRefresh = false) => {
            if (forceRefresh) {
                sourceTreeLoadedCache.clear();
                sourceTreeExpandedKeys.value = [];
                sourceTreeFindResults.value = [];
            } else if (sourceTreeData.value.length > 0) {
                return;
            }
            sourceTreeLoading.value = true;
            sourceTreeError.value = '';
            try {
                const res = await sourcesApi.getAll();
                sourceTreeData.value = adaptSourcesToTreeRoots(res.data || []);
            } catch (err) {
                sourceTreeError.value = err.response?.data?.error || err.message || '加载数据源目录失败';
            } finally {
                sourceTreeLoading.value = false;
            }
        };

        const handleSourceTreeLoad = async (node) => {
            if (!node || !node.path || node.isLeaf) return;
            if (sourceTreeLoadedCache.has(node.path)) {
                node.children = sourceTreeLoadedCache.get(node.path);
                return;
            }
            const res = await fileSystemApi.browse(node.path, false);
            const children = adaptBrowseEntriesToChildren(res.data?.entries || [], node);
            sourceTreeLoadedCache.set(node.path, children);
            node.children = children;
        };

        const openSourceTreeFile = async (filePath, sourceRoot = '') => {
            if (!filePath) return;
            // 穿透查找结果为展示标签 `[源名] rel`，需还原为绝对路径后再加载；树节点点击为绝对路径，解析返回 null 走原逻辑
            const resolved = resolveFindFileLabel(filePath, sourceTreeData.value);
            const targetPath = resolved ? resolved.path : filePath;
            const targetRoot = resolved ? resolved.sourceRoot : (sourceRoot || '');
            await loadFile(targetPath, targetRoot, 1);
            if (headings.value.length > 0) {
                sidebarTab.value = 'toc';
            }
            if (isMobile.value) {
                mobileDrawerVisible.value = false;
            }
        };

        const sourceTreeNodeProps = ({ option }) => ({
            onClick: () => {
                if (option.isLeaf) {
                    openSourceTreeFile(option.path, option.sourceRoot || '');
                } else {
                    const keys = sourceTreeExpandedKeys.value;
                    const idx = keys.indexOf(option.key);
                    if (idx >= 0) {
                        sourceTreeExpandedKeys.value = keys.filter(k => k !== option.key);
                    } else {
                        sourceTreeExpandedKeys.value = [...keys, option.key];
                    }
                }
            }
        });

        const handleSourceTreeDeepFind = async () => {
            const q = sourceTreeFilterQuery.value.trim();
            if (!q) {
                sourceTreeFindResults.value = [];
                return;
            }
            sourceTreeFindLoading.value = true;
            try {
                const glob = q.includes('*') ? q : `*${q}*`;
                const res = await fileSystemApi.findFiles(null, glob, 40);
                const list = res.data?.files || res.data || [];
                sourceTreeFindResults.value = Array.isArray(list) ? list : [];
            } catch {
                sourceTreeFindResults.value = [];
            } finally {
                sourceTreeFindLoading.value = false;
            }
        };

        // 侧边栏折叠与激活 Tab（移动端默认折叠以保证正文视口宽度）
        const { isMobile } = useBreakpoints();
        const sidebarTab = ref('toc');
        const sidebarCollapsed = ref(isMobile.value);
        const mobileDrawerVisible = ref(false);
        watch(isMobile, (mobile) => {
            sidebarCollapsed.value = mobile;
        });

        // 沉浸全屏模式 (Pure Zen Mode + OS Fullscreen + 受控工具栏 + 可折叠微胶囊)
        const isZenMode = ref(false);
        const isOsFullscreen = ref(false);
        const zenHeaderHovered = ref(false);
        const zenPillExpanded = ref(false);
        const zenPillHovered = ref(false);
        const toggleZenMode = () => {
            isZenMode.value = !isZenMode.value;
            zenHeaderHovered.value = false;
            zenPillExpanded.value = false;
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
        const globalSearchTruncated = ref(false);
        const hitJumpPopoverShow = ref(false);
        const hitJumpIndexInput = ref(1);
        const hitJumpLineInput = ref(1);
        const tocFilterHitsOnly = ref(false);
        const selectedEncoding = ref('auto');
        const detectedEncodingLabel = ref('');
        const textHealthStatus = ref('Clean');
        const encodingDiagnosticReason = ref('');
        const encodingOptions = [
            { label: '编码: 自动探测', value: 'auto' },
            { label: 'UTF-8', value: 'utf-8' },
            { label: 'GB18030 (GBK)', value: 'gb18030' },
            { label: 'Big5 (繁体)', value: 'big5' },
            { label: 'Shift_JIS (日文)', value: 'shift_jis' },
            { label: 'UTF-16 LE', value: 'utf-16' },
            { label: '尝试修复双重乱码', value: 'repair-mojibake' }
        ];
        const handleEncodingChange = async (val) => {
            selectedEncoding.value = val || 'auto';
            windowStrategy.reset();
            const anchorLine = Math.max(1, Number(lineJumpInput.value || targetLine.value || windowStartLine.value || 1));
            await loadStreamingWindow(anchorLine, true);
        };
        const desktopSourceScrollRef = ref(null);
        const desktopTocScrollRef = ref(null);
        const mobileSourceScrollRef = ref(null);
        const mobileTocScrollRef = ref(null);
        const sourceTreeScrollTop = ref(0);
        const tocScrollTop = ref(0);
        const onSourceTreeScroll = (e) => {
            if (e?.target) sourceTreeScrollTop.value = e.target.scrollTop;
        };
        const onTocScroll = (e) => {
            if (e?.target) tocScrollTop.value = e.target.scrollTop;
        };
        const restoreSidebarScroll = () => {
            nextTick(() => {
                requestAnimationFrame(() => {
                    const sVal = sourceTreeScrollTop.value;
                    const tVal = tocScrollTop.value;
                    if (sidebarTab.value === 'sources' && sVal > 0) {
                        if (desktopSourceScrollRef.value) desktopSourceScrollRef.value.scrollTop = sVal;
                        if (mobileSourceScrollRef.value) mobileSourceScrollRef.value.scrollTop = sVal;
                    }
                    if (sidebarTab.value === 'toc' && tVal > 0) {
                        if (desktopTocScrollRef.value) desktopTocScrollRef.value.scrollTop = tVal;
                        if (mobileTocScrollRef.value) mobileTocScrollRef.value.scrollTop = tVal;
                    }
                });
            });
        };
        watch([sidebarTab, mobileDrawerVisible, sidebarCollapsed], () => restoreSidebarScroll());
        watch(currentPath, () => { tocScrollTop.value = 0; });

        // O(M + H) 仅依赖 [headings, findHits]，翻页/步进零重算
        const tocHitHeatmap = computed(() => computeTocHitHeatmap(headings.value, findHits.value));
        const visibleTocHeadings = computed(() => {
            const list = headings.value || [];
            const map = tocHitHeatmap.value.byHeadingIndex;
            const onlyHits = tocFilterHitsOnly.value && tocHitHeatmap.value.hitChapterCount > 0;
            const out = [];
            for (let i = 0; i < list.length; i++) {
                if (onlyHits && !map.has(i)) continue;
                out.push({ heading: list[i], origIdx: i, hitStat: map.get(i) || null });
            }
            return out;
        });

        const jumpToHitIndex = async (idx) => {
            if (!findHits.value.length) return;
            const clamped = Math.min(findHits.value.length - 1, Math.max(0, idx));
            activeHitIndex.value = clamped;
            hitJumpIndexInput.value = clamped + 1;
            hitJumpLineInput.value = findHits.value[clamped].line;
            await scrollToTargetLine(findHits.value[clamped].line, true);
        };

        const handleHitJumpByIndex = async () => {
            if (!findHits.value.length) return;
            const idx = findHitIndexByNumber(findHits.value, hitJumpIndexInput.value);
            hitJumpPopoverShow.value = false;
            await jumpToHitIndex(idx);
        };

        const handleHitJumpByLine = async () => {
            if (!findHits.value.length) return;
            const idx = findNearestHitIndexByLine(findHits.value, hitJumpLineInput.value, 'forward');
            hitJumpPopoverShow.value = false;
            await jumpToHitIndex(idx);
        };

        const jumpToHitNearCurrentLine = async () => {
            if (!findHits.value.length) return;
            const idx = findNearestHitIndexByLine(findHits.value, targetLine.value || 1, 'forward');
            hitJumpPopoverShow.value = false;
            await jumpToHitIndex(idx);
        };

        const toggleFindWidget = () => {
            findWidgetVisible.value = !findWidgetVisible.value;
            if (findWidgetVisible.value && highlightQuery.value) {
                findQuery.value = highlightQuery.value;
                findIsRegex.value = isRegexHighlight.value;
                executeFindSearch();
            }
        };

        const executeFindSearch = () => {
            globalSearchTruncated.value = false;
            if (!findQuery.value.trim()) {
                findHits.value = [];
                activeHitIndex.value = -1;
                highlightQuery.value = '';
                tocFilterHitsOnly.value = false;
                return;
            }
            highlightQuery.value = findQuery.value;
            isRegexHighlight.value = findIsRegex.value;
            findHits.value = ReaderSearchEngine.findKeywordMatches(fileLines.value, findQuery.value, findIsRegex.value);
            if (findHits.value.length > 0) {
                activeHitIndex.value = 0;
                hitJumpIndexInput.value = 1;
                hitJumpLineInput.value = findHits.value[0].line;
                scrollToTargetLine(findHits.value[0].line, true);
            } else {
                activeHitIndex.value = -1;
            }
        };

        const handleFindNext = () => {
            if (findHits.value.length === 0) return;
            const curHit = findHits.value[activeHitIndex.value];
            if (shouldAutoSyncCursor(curHit?.line, targetLine.value, isStreamingWindow.value, windowStartLine.value, windowEndLine.value)) {
                const syncedIdx = findNearestHitIndexByLine(findHits.value, targetLine.value, 'forward');
                jumpToHitIndex(syncedIdx);
                return;
            }
            const nextIdx = (activeHitIndex.value + 1) % findHits.value.length;
            jumpToHitIndex(nextIdx);
        };

        const handleFindPrev = () => {
            if (findHits.value.length === 0) return;
            const curHit = findHits.value[activeHitIndex.value];
            if (shouldAutoSyncCursor(curHit?.line, targetLine.value, isStreamingWindow.value, windowStartLine.value, windowEndLine.value)) {
                const syncedIdx = findNearestHitIndexByLine(findHits.value, targetLine.value, 'backward');
                jumpToHitIndex(syncedIdx);
                return;
            }
            const prevIdx = (activeHitIndex.value - 1 + findHits.value.length) % findHits.value.length;
            jumpToHitIndex(prevIdx);
        };

        const handleFindClose = () => {
            findWidgetVisible.value = false;
        };

        // 流式大文件跨窗口全局搜索（状态机 + AbortController 防竞态 + 单文件无截断行号检索）
        const globalSearching = ref(false);
        let globalSearchAbortController = null;
        const cancelGlobalStreamingSearch = () => {
            if (globalSearchAbortController) {
                try { globalSearchAbortController.abort(); } catch { /* ignore */ }
                globalSearchAbortController = null;
            }
            globalSearching.value = false;
        };
        const handleGlobalStreamingSearch = async () => {
            const q = findQuery.value.trim();
            if (!q || !currentPath.value) return;
            cancelGlobalStreamingSearch();
            const controller = new AbortController();
            globalSearchAbortController = controller;
            globalSearching.value = true;
            try {
                highlightQuery.value = q;
                isRegexHighlight.value = findIsRegex.value;
                const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
                const searchLines = currentDocument.value
                    ? documentReaderApi.searchLines.bind(null, currentDocument.value)
                    : fileSystemApi.searchLines;
                const res = await searchLines({
                    path: currentPath.value,
                    pattern: q,
                    isRegex: findIsRegex.value,
                    caseSensitive: false,
                    sourcePath: effectiveSourcePath || undefined,
                    maxMatches: 20000
                }, { signal: controller.signal });
                if (globalSearchAbortController !== controller) return;
                const lineNumbers = res.data?.lineNumbers || [];
                const lineHitCounts = res.data?.lineHitCounts || [];
                if (lineNumbers.length > 0) {
                    findHits.value = lineNumbers.map((lineNum, idx) => ({
                        line: lineNum,
                        lineIndex: -1,
                        matchText: q,
                        charOffset: 0,
                        hitCount: lineHitCounts[idx] || 1
                    }));
                    const curLine = targetLine.value || 1;
                    const nearestIdx = findHits.value.findIndex(h => h.line >= curLine);
                    const startIdx = nearestIdx >= 0 ? nearestIdx : 0;
                    activeHitIndex.value = startIdx;
                    hitJumpIndexInput.value = startIdx + 1;
                    hitJumpLineInput.value = findHits.value[startIdx].line;
                    globalSearchTruncated.value = Boolean(res.data?.truncated);
                    await scrollToTargetLine(findHits.value[startIdx].line, true);
                    const totalOcc = res.data?.totalOccurrences ?? lineNumbers.length;
                    const truncTip = res.data?.truncated ? '（已达上限截断）' : '';
                    message.success(`全文检索命中 ${totalOcc} 处（分布于 ${findHits.value.length} 行）${truncTip} · ${res.data?.elapsedMs ?? 0} ms`);
                } else {
                    findHits.value = [];
                    activeHitIndex.value = -1;
                    globalSearchTruncated.value = false;
                    message.info('全局文件内未找到匹配项');
                }
            } catch (err) {
                if (err?.name === 'CanceledError' || err?.name === 'AbortError' || err?.code === 'ERR_CANCELED') {
                    return;
                }
                console.warn('流式全局搜索失败:', err);
                message.warning('全局搜索失败，已保留当前窗口检索');
            } finally {
                if (globalSearchAbortController === controller) {
                    globalSearchAbortController = null;
                    globalSearching.value = false;
                }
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
        const nerEnabled = ref(readLayoutPreference(LayoutPreferenceKey.READER_NER_ENABLED, false));
        const nerLoading = ref(false);
        const knownEntities = ref([]);
        let nerGeneration = 0;

        // 字典匹配门面：小实体集走 Trie，大实体集自动切 AC（扁平 TypedArray），
        // 归一化策略在构建与扫描两侧保持一致。
        // 大字典（≥ WORKER_DICT_THRESHOLD 条）在 Worker 构建自动机，主线程保持可交互；
        // 构建完成前返回空匹配器（实体标注暂时不出现），完成后按指纹替换。
        const WORKER_DICT_THRESHOLD = 5000;
        const emptyMatcher = { id: 'empty', size: 0, scan() {}, matchAll() { return []; } };
        const workerMatcherClient = new WorkerMatcherClient();
        // shallowRef：自动机是含 TypedArray 的类实例，深层响应式代理会显著拖慢扫描
        const workerAutomaton = shallowRef({ fingerprint: '', matcher: null });
        // 与 createDictionaryMatcher 的去重/契约归一化保持一致，保证 patternIndex 与 entries 对齐
        const entityEntries = computed(() => normalizeDictionaryEntries(knownEntities.value));
        const entityMatcherEntries = computed(() => entityEntries.value.map(mergeEntryWithSource));
        const entityNames = computed(() => entityEntries.value.map(e => e.key));
        const entityFingerprint = computed(() => MatcherCache.fingerprint(entityNames.value));

        const warmLargeEntityAutomaton = async () => {
            const names = entityNames.value;
            if (names.length < WORKER_DICT_THRESHOLD) return;
            const fingerprint = entityFingerprint.value;
            if (workerAutomaton.value.fingerprint === fingerprint) return;
            const built = await workerMatcherClient.build(names, {});
            if (!built.viaWorker) return;
            // 构建期间字典可能已切换：指纹不一致则丢弃
            if (entityFingerprint.value !== fingerprint) return;
            workerAutomaton.value = { fingerprint, matcher: built.matcher };
        };

        const entityMatcherBundle = computed(() => {
            const names = entityNames.value;
            if (names.length >= WORKER_DICT_THRESHOLD) {
                const cached = workerAutomaton.value;
                if (cached.matcher && cached.fingerprint === entityFingerprint.value) {
                    return {
                        matcher: cached.matcher,
                        entries: entityMatcherEntries.value,
                        names,
                        caseFold: false,
                        matchMode: 'any'
                    };
                }
                return { matcher: emptyMatcher, entries: [], names: [], caseFold: false, matchMode: 'any' };
            }
            return createDictionaryMatcher(knownEntities.value);
        });
        const markdownHighlightController = new HighlightController({
            document: typeof document !== 'undefined' ? document : null,
            limit: 1000
        });

        const loadDocumentEntities = async () => {
            if (!nerEnabled.value || !currentPath.value || currentDocument.value) return;
            const gen = ++nerGeneration;
            const targetPath = currentPath.value;
            nerLoading.value = true;
            try {
                const res = await graphApi.documentEntities(targetPath, undefined, 80);
                if (gen !== nerGeneration || targetPath !== currentPath.value) return;
                const list = res.data?.entities || [];
                const resolvedKbId = res.data?.kbId ?? null;
                knownEntities.value = list.map(e => {
                    const name = e.name ?? e.Name ?? '';
                    const type = e.type ?? e.Type ?? 'TERM';
                    const frequency = e.frequency ?? e.Frequency ?? 1;
                    const description = e.description ?? e.Description ?? '文档关联实体';
                    const nodeId = e.nodeId ?? e.NodeId ?? null;
                    const kbId = e.kbId ?? e.KbId ?? resolvedKbId;
                    const docCount = e.docCount ?? e.DocCount ?? 0;
                    const chapterCount = e.chapterCount ?? e.ChapterCount ?? 0;
                    const relatedEntities = e.relatedEntities ?? e.RelatedEntities ?? null;
                    return {
                        name,
                        type,
                        frequency,
                        description,
                        nodeId,
                        kbId,
                        hasGraphNode: Boolean(nodeId),
                        docCount,
                        chapterCount,
                        relatedEntities,
                        meta: resolveEntityMeta(type)
                    };
                }).filter(e => e.name);
                entityHoverDetails.value = entityHoverService.seedFromDocumentEntities(
                    knownEntities.value,
                    resolvedKbId,
                    resolveEntityMeta
                );
            } catch (e) {
                console.debug('获取文档实体失败（静默降级）:', e?.message);
            } finally {
                if (gen === nerGeneration) {
                    nerLoading.value = false;
                    if (entityNames.value.length >= WORKER_DICT_THRESHOLD) {
                        warmLargeEntityAutomaton();
                    }
                }
            }
        };

        watch(nerEnabled, (val) => {
            writeLayoutPreference(LayoutPreferenceKey.READER_NER_ENABLED, val);
            if (val) {
                loadDocumentEntities();
            }
        });

        watch(currentPath, (newPath, oldPath) => {
            if (newPath !== oldPath) {
                cancelGlobalStreamingSearch();
                globalSearchTruncated.value = false;
                tocFilterHitsOnly.value = false;
                knownEntities.value = [];
                entityHoverService.resetForDocument(null);
                entityHoverDetails.value = {};
                hoveredEntityCard.value = { visible: false, x: 0, y: 0, entity: null };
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

        // 实体悬浮卡片增强：窗口频次统计 + 图谱共现邻居/关联文档懒加载缓存
        const entityMapByName = computed(() => {
            const map = new Map();
            for (const ent of knownEntities.value) {
                if (ent?.name) map.set(ent.name, ent);
            }
            return map;
        });

        const entityHoverService = new EntityHoverService({ maxEntries: 200 });
        const entityHoverDetails = ref({});
        const hoveredEntityCard = ref({ visible: false, x: 0, y: 0, entity: null });
        let entityHoverOpenTimer = null;
        let entityHoverCloseTimer = null;

        const computeEntityWindowStats = (name) => {
            if (!name || !Array.isArray(fileLines.value) || fileLines.value.length === 0) {
                return { windowHits: 0, firstWindowLine: null };
            }
            let hits = 0;
            let firstLine = null;
            for (const item of fileLines.value) {
                const txt = item?.text;
                if (!txt || txt.indexOf(name) === -1) continue;
                let idx = 0;
                while ((idx = txt.indexOf(name, idx)) !== -1) {
                    hits++;
                    if (firstLine === null) firstLine = item.line;
                    idx += name.length;
                }
            }
            return { windowHits: hits, firstWindowLine: firstLine };
        };

        const ensureEntityHoverDetails = async (entity) => {
            const name = entity?.name;
            if (!name) return;
            await entityHoverService.requestHoverSummary(entity, {
                computeWindowStats: computeEntityWindowStats,
                resolveMeta: resolveEntityMeta,
                fetchSummary: (params) => graphApi.entitySummary(params),
                onStateChange: (targetName, entry) => {
                    if (!entry) {
                        if (entityHoverDetails.value[targetName]?.loading) {
                            const next = { ...entityHoverDetails.value };
                            delete next[targetName];
                            entityHoverDetails.value = next;
                        }
                        return;
                    }
                    entityHoverDetails.value = {
                        ...entityHoverDetails.value,
                        [targetName]: entry
                    };
                }
            });
        };

        const cancelEntityHoverClose = () => {
            if (entityHoverCloseTimer) {
                clearTimeout(entityHoverCloseTimer);
                entityHoverCloseTimer = null;
            }
        };

        const scheduleEntityHoverClose = () => {
            cancelEntityHoverClose();
            if (entityHoverOpenTimer) {
                clearTimeout(entityHoverOpenTimer);
                entityHoverOpenTimer = null;
            }
            entityHoverService.cancelActive();
            entityHoverCloseTimer = setTimeout(() => {
                hoveredEntityCard.value = { visible: false, x: 0, y: 0, entity: null };
            }, 180);
        };

        const handleMarkdownEntityMouseOver = (e) => {
            const entityEl = e.target?.closest?.('.reader-ner-entity');
            if (!entityEl) return;
            const name = entityEl.getAttribute('data-entity-name');
            if (!name) return;
            const entity = entityMapByName.value.get(name);
            if (!entity) return;

            cancelEntityHoverClose();
            if (entityHoverOpenTimer) clearTimeout(entityHoverOpenTimer);

            const rect = entityEl.getBoundingClientRect();
            entityHoverOpenTimer = setTimeout(() => {
                const cardWidth = 300;
                const vw = typeof window !== 'undefined' ? window.innerWidth : 1200;
                const vh = typeof window !== 'undefined' ? window.innerHeight : 800;
                const x = Math.min(Math.max(12, rect.left), Math.max(12, vw - cardWidth - 16));
                const showAbove = rect.bottom + 210 > vh && rect.top > 210;
                const y = showAbove ? Math.max(12, rect.top - 8) : Math.min(vh - 16, rect.bottom + 8);

                hoveredEntityCard.value = {
                    visible: true,
                    x,
                    y,
                    placeAbove: showAbove,
                    entity
                };
                ensureEntityHoverDetails(entity);
            }, 110);
        };

        const handleMarkdownEntityMouseOut = (e) => {
            const fromEntity = e.target?.closest?.('.reader-ner-entity');
            if (!fromEntity) return;
            const toEl = e.relatedTarget;
            if (toEl && (fromEntity.contains(toEl) || toEl.closest?.('.reader-entity-hover-card'))) return;
            scheduleEntityHoverClose();
        };

        // 书籍/文本阅读字号调节与全书进度计算
        const readerFontSize = ref(readPreferenceValue(LayoutPreferenceKey.READER_FONT_SIZE, 15));
        watch(readerFontSize, (value) => writePreferenceValue(LayoutPreferenceKey.READER_FONT_SIZE, value));
        watch(
            [selectedLine, renderedHtml, viewerMode, paginationMode],
            () => {
                if (viewerMode.value === ViewerMode.MARKDOWN) {
                    nextTick(() => applyMarkdownActiveLineHighlight());
                }
            }
        );
        watch(
            [paginationMode, viewerMode, renderedHtml, () => displayLines.value.length, readerFontSize, readerLineHeight, readingWidth, readingFont, isZenMode, reflowMode],
            () => {
                if (paginationMode.value === 'paged') {
                    if (pendingPagedAnchorLine != null) {
                        const anchor = pendingPagedAnchorLine;
                        nextTick(() => measurePagedLayout({ targetLine: anchor }));
                    } else {
                        nextTick(() => measurePagedLayout({ keepPageRatio: true }));
                    }
                }
            }
        );
        const adjustFontSize = (delta) => {
            readerFontSize.value = Math.min(24, Math.max(12, readerFontSize.value + delta));
        };
        const readingProgressPercent = computed(() => {
            const total = Math.max(1, totalLines.value || 1);
            const cur = Math.min(total, Math.max(1, targetLine.value || 1));
            return Math.round((cur / total) * 1000) / 10;
        });
        const jumpAdjacentChapter = (dir) => {
            if (!headings.value || headings.value.length === 0) return;
            const cur = targetLine.value || 1;
            if (dir > 0) {
                const nextH = headings.value.find(h => h.lineNumber > cur);
                if (nextH) scrollToTargetLine(nextH.lineNumber, true);
            } else {
                const prevList = headings.value.filter(h => h.lineNumber < cur);
                if (prevList.length > 0) scrollToTargetLine(prevList[prevList.length - 1].lineNumber, true);
            }
        };

        // 增强高亮与实体片段生成器（字典匹配门面：小字典 Trie / 大字典 AC，单次线性扫描）
        // 每轮查询预编译一次正则，逐行复用（避免逐行 new RegExp）。
        const highlightRegex = computed(() => compileHighlightPattern(highlightQuery.value, isRegexHighlight.value));
        const buildKeywordSegments = (text) => {
            const raw = splitHighlightSegmentsWith(highlightRegex.value, text);
            const ranges = [];
            let offset = 0;
            for (const seg of raw) {
                const length = seg.text.length;
                if (seg.match) ranges.push({ start: offset, end: offset + length, kind: 'keyword' });
                offset += length;
            }
            return ranges;
        };

        const getLineSegments = (text) => {
            const keywordRanges = buildKeywordSegments(text);
            if (!nerEnabled.value || knownEntities.value.length === 0) {
                return keywordRanges.length === 0
                    ? [{ text: text == null ? '' : String(text), isKeyword: false, entity: null }]
                    : buildSegments(text, null, keywordRanges).map(s => ({
                        text: s.text,
                        isKeyword: s.kind === 'keyword',
                        entity: null
                    }));
            }
            return buildSegments(text, entityMatcherBundle.value, keywordRanges).map(s => ({
                text: s.text,
                isKeyword: s.kind === 'keyword',
                entity: s.kind === 'entity' ? s.entry : null
            }));
        };

        watch([nerEnabled, currentPath, () => knownEntities.value.length], () => {
            markdownHighlightController.clear();
        });

        const displayMarkdownHtml = computed(() => {
            const html = renderedHtml.value;
            if (!html || !nerEnabled.value || knownEntities.value.length === 0 || typeof document === 'undefined') {
                return html;
            }
            try {
                const root = document.createElement('div');
                root.innerHTML = html;
                // 实体标注：span 分段渲染（保留 hover 交互），关键词高亮交给 CSS Custom Highlight API
                const result = markdownHighlightController.run(root, {
                    bundle: entityMatcherBundle.value,
                    keyword: '',
                    isRegex: false,
                    preferDom: true,
                    prioritize: true,
                    onEntity: (el, entity) => {
                        const meta = entity?.meta || resolveEntityMeta(entity?.type);
                        el.style.borderBottom = '2px dashed ' + (meta.color || '#18a058');
                        el.style.background = meta.bg || 'rgba(24, 160, 88, 0.08)';
                        el.style.borderRadius = '2px';
                        el.style.padding = '0 2px';
                        el.style.cursor = 'pointer';
                    }
                });
                if (!result.applied) return html;
                return root.innerHTML;
            } catch {
                return html;
            }
        });

        // 关键词高亮：CSS Custom Highlight API（零 DOM 改动）；不支持的浏览器静默跳过，
        // 行模式与不支持环境仍走 <mark> 分段。::highlight() 不支持 hover/事件，故只用于纯视觉层。
        const keywordHighlightController = supportsHighlightApi()
            ? new HighlightController({ document: globalThis.document, name: 'dictionary-keyword', limit: 500 })
            : null;

        const applyKeywordHighlights = () => {
            if (!keywordHighlightController) return;
            const container = markdownContainerRef.value;
            if (!container || viewerMode.value !== ViewerMode.MARKDOWN) {
                keywordHighlightController.clear();
                return;
            }
            const query = highlightQuery.value;
            if (!query || !query.trim()) {
                keywordHighlightController.clear();
                return;
            }
            keywordHighlightController.run(container, {
                bundle: null,
                keyword: query,
                isRegex: isRegexHighlight.value,
                limit: 500
            });
        };

        watch([highlightQuery, isRegexHighlight, displayMarkdownHtml, viewerMode], () => {
            if (viewerMode.value !== ViewerMode.MARKDOWN) {
                keywordHighlightController?.clear();
                return;
            }
            nextTick(() => applyKeywordHighlights());
        });

        // 动态页面：v-html 被替换、内容懒加载或插件改写 DOM 后，旧 Range 会失效，
        // 用 MutationObserver 做防抖重算（不重扫字典实体，只重建关键词高亮层）。
        const markdownMutationWatcher = new DomMutationWatcher({
            MutationObserverCtor: typeof MutationObserver !== 'undefined' ? MutationObserver : null,
            onChange: () => { if (viewerMode.value === ViewerMode.MARKDOWN) nextTick(() => applyKeywordHighlights()); },
            debounceMs: 250
        });
        watch([markdownContainerRef, viewerMode], () => {
            if (viewerMode.value === ViewerMode.MARKDOWN && markdownContainerRef.value) {
                markdownMutationWatcher.attach(markdownContainerRef.value);
            } else {
                markdownMutationWatcher.detach();
            }
        }, { flush: 'post' });
        onMounted(() => {
            nextTick(() => {
                if (viewerMode.value === ViewerMode.MARKDOWN && markdownContainerRef.value) {
                    markdownMutationWatcher.attach(markdownContainerRef.value);
                }
            });
        });

        onUnmounted(() => {
            if (entityHoverOpenTimer) {
                clearTimeout(entityHoverOpenTimer);
                entityHoverOpenTimer = null;
            }
            if (entityHoverCloseTimer) {
                clearTimeout(entityHoverCloseTimer);
                entityHoverCloseTimer = null;
            }
            entityHoverService.cancelActive();
            markdownMutationWatcher.detach();
            workerMatcherClient.terminate();
            keywordHighlightController?.clear();
            markdownHighlightController.clear();
        });

        // ------------------------------------------------------------------
        // 适配器 / 策略 / 观察者：把视口、数据供给与并发控制从视图层剥离
        // ------------------------------------------------------------------
        const viewerAdapter = new VirtualListAdapter({
            getInstance: () => virtualListRef.value,
            getItems: () => displayLines.value,
            itemSize: 28
        });
        const windowStrategy = new ReaderWindowStrategy({
            maxLines: windowMaxLines.value
        });
        watch(windowMaxLines, (value) => {
            const nextMax = windowStrategy.setMaxLines(value);
            writePreferenceValue(LayoutPreferenceKey.READER_WINDOW_MAX_LINES, nextMax);
        });
        const tocSyncGuard = new TocSyncGuard();
        let lastProgressSyncAt = 0;
        const syncReadingProgressFromViewport = (snapshot, { force = false } = {}) => {
            if (!snapshot || loading.value || loadingMore.value || !currentPath.value) return;
            // 编程式跳转保护期内禁止滚动回调反向覆写 targetLine / activeHeadingIndex
            if (tocSyncGuard.isLocked()) return;
            const now = Date.now();
            if (!force && now - lastProgressSyncAt < 250) return;
            lastProgressSyncAt = now;

            let currentLine = 0;
            if (ReaderStrategyFactory.isLineBasedMode(viewerMode.value)) {
                try {
                    const anchor = viewerAdapter.captureAnchor();
                    if (anchor && anchor.line > 0) currentLine = anchor.line;
                } catch {
                    // ignore when virtual list is transitioning
                }
            } else if (viewerMode.value === ViewerMode.MARKDOWN) {
                const mdLine = captureMarkdownAnchor(markdownContainerRef.value);
                if (mdLine && mdLine > 0) currentLine = mdLine;
            }
            // 过渡帧未捕获到真实锚点时直接跳过，严禁回退为 scrollTop/maxScroll 线性估算覆写选中态
            if (!currentLine || currentLine <= 0) return;

            const clamped = Math.min(Math.max(1, totalLines.value || 1), Math.max(1, currentLine));
            if (clamped !== targetLine.value) {
                targetLine.value = clamped;
                lineJumpInput.value = clamped;
                saveReadingProgress(currentPath.value, clamped);
            }
        };

        const viewportSentinel = new ReaderViewportSentinel({
            onUserInteract: () => {
                tocSyncGuard.cancelLock();
            },
            onReachEnd: () => {
                // 窗口重置 / 任意行跳转期间禁止自动续读，避免定位滚动被误判为「贴底」
                if (loading.value || !autoLoadEnabled.value || !isStreamingWindow.value || loadingMore.value) return false;
                if (windowEndLine.value >= totalLines.value) return false;
                if (!stateMachine.can('EXPAND_NEXT')) return false;
                handleLoadMore('next', { auto: true });
                return true;
            },
            onReachStart: () => {
                // 触顶自动向上续读：prepend 后由锚点补偿保持视口，不会打断阅读
                if (loading.value || !autoLoadEnabled.value || !isStreamingWindow.value || loadingMore.value) return false;
                if (windowStartLine.value <= 1) return false;
                if (!stateMachine.can('EXPAND_PREV')) return false;
                handleLoadMore('prev', { auto: true });
                return true;
            },
            onScroll: (snapshot) => {
                if (!snapshot) return;
                syncReadingProgressFromViewport(snapshot);
                if (!isStreamingWindow.value) return;
                const base = {
                    distanceFromEnd: snapshot.distanceFromEnd,
                    scrollTop: snapshot.scrollTop,
                    windowStart: windowStartLine.value,
                    windowEnd: windowEndLine.value,
                    totalLines: totalLines.value
                };
                if (shouldPrefetch({ ...base, direction: 'next' })) prefetchChunk('next');
                if (shouldPrefetch({ ...base, direction: 'prev' })) prefetchChunk('prev');
            }
        });

        const attachViewportSentinel = () => {
            try {
                if (ReaderStrategyFactory.isLineBasedMode(viewerMode.value)) {
                    const container = viewerAdapter.getScrollContainer();
                    // 虚拟列表用 transform 定位可见块，浏览器 scroll anchoring 的锚点
                    // 选择会被 transform/尺寸变化等抑制触发器打断，且可能与手动补偿叠加。
                    // 显式关闭后由 restoreAnchor 统一负责视口稳定。
                    container.style.overflowAnchor = 'none';
                    viewportSentinel.attach(container);
                } else if (viewerMode.value === ViewerMode.MARKDOWN && markdownContainerRef.value) {
                    viewportSentinel.attach(markdownContainerRef.value);
                }
            } catch (err) {
                // 首次渲染时容器可能尚未挂载，由 loadStreamingWindow 成功后重试
                console.debug('[Reader] 视口哨兵挂载延后:', err?.message);
            }
        };

        const breadcrumbParts = computed(() => {
            if (!currentPath.value) return [];
            if (currentDocument.value) return fileName.value ? [{ name: fileName.value, path: currentPath.value }] : [];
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
            const jumpSeq = tocSyncGuard.beginJump(lineNum);
            targetLine.value = lineNum;
            lineJumpInput.value = lineNum;
            if (currentPath.value) {
                saveReadingProgress(currentPath.value, lineNum);
            }

            // 若在流式模式下且目标行超出当前已载入的窗口范围，先拉取包含该行的窗口
            if (isStreamingWindow.value && (lineNum < windowStartLine.value || lineNum > windowEndLine.value)) {
                if (paginationMode.value === 'paged') {
                    pendingPagedAnchorLine = lineNum;
                }
                await loadStreamingWindow(lineNum, true);
                return;
            }

            if (paginationMode.value === 'paged' && viewerMode.value !== ViewerMode.BINARY && pagedInnerRef.value) {
                pendingPagedAnchorLine = lineNum;
                await measurePagedLayout({ targetLine: lineNum });
                if (tocSyncGuard.isStale(jumpSeq)) return;
            } else if (ReaderStrategyFactory.isLineBasedMode(viewerMode.value)) {
                const itemIndex = findReflowedLineIndex(displayLines.value, lineNum);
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
                selectedLine.value = lineNum;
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

        const streamingBarCollapsed = ref(Boolean(readPreferenceValue('reader_streaming_bar_collapsed', true)));
        const toggleStreamingBar = () => {
            streamingBarCollapsed.value = !streamingBarCollapsed.value;
            writePreferenceValue('reader_streaming_bar_collapsed', streamingBarCollapsed.value);
            if (paginationMode.value === 'paged') {
                nextTick(() => measurePagedLayout({ keepPageRatio: true }));
            }
        };

        const activeHeadingIndex = computed(() => {
            const list = headings.value;
            if (!list || list.length === 0) return -1;
            const line = targetLine.value || 1;
            let active = -1;
            for (let i = 0; i < list.length; i++) {
                if (list[i].lineNumber <= line) active = i;
                else break;
            }
            return active;
        });

        const handleTOCClick = async (heading) => {
            if (heading?.lineNumber) {
                await scrollToTargetLine(heading.lineNumber, true);
            }
        };

        watch(activeHeadingIndex, async (idx) => {
            if (idx < 0) return;
            await nextTick();
            const containers = [desktopTocScrollRef.value];
            if (mobileDrawerVisible.value && mobileTocScrollRef.value) {
                containers.push(mobileTocScrollRef.value);
            }
            for (const container of containers) {
                if (!container) continue;
                const activeEl = container.querySelector(`[data-toc-idx="${idx}"]`);
                activeEl?.scrollIntoView?.({ block: 'nearest', behavior: 'auto' });
            }
        });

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
            if (currentDocument.value) return;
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
            const file = currentPath.value;
            const request = currentDocument.value ? documentLoad : null;
            loading.value = true;
            errorMessage.value = '';
            viewportSentinel.disarm();
            stateMachine.abortPending();
            windowStrategy.reset();
            try {
                const effectiveSourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
                const range = ReaderStrategyFactory.calculateWindowRange(centerLine, totalLines.value, TIER_LIMITS.DEFAULT_WINDOW_SIZE);
                const res = await readCurrentRange(file, range.startLine, range.endLine, effectiveSourcePath,
                    request ? { signal: request.signal } : {}, selectedEncoding.value);
                if (request?.signal.aborted || file !== currentPath.value) return;
                const data = res.data;
                if (data?.detectedEncoding) detectedEncodingLabel.value = data.detectedEncoding;
                if (data?.textHealthStatus) textHealthStatus.value = data.textHealthStatus;
                encodingDiagnosticReason.value = data?.diagnosticReason || '';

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

                // 流式窗口：Markdown 文件保留渲染/源码当前选择（默认由 loadFile 设为渲染模式），非 Markdown 文件走源码视图
                if (!isMarkdownFile.value && viewerMode.value === ViewerMode.MARKDOWN) {
                    viewerMode.value = ReaderStrategyFactory.resolveMode(currentDocument.value ? fileName.value : currentPath.value, false);
                }
                compileStreamingMarkdownIfNeeded();
                stateMachine.setReady(totalLines.value);

                await nextTick();
                attachViewportSentinel();
                await scrollToTargetLine(centerLine, true);
            } catch (err) {
                if (request?.signal.aborted || file !== currentPath.value) return;
                console.error('流式加载窗口失败:', err);
                const msg = err.response?.data?.error || err.message || '流式读取内容失败';
                errorMessage.value = msg;
                stateMachine.setError(msg);
            } finally {
                if (!request?.signal.aborted && file === currentPath.value) loading.value = false;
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
                    const res = await readCurrentRange(
                        currentPath.value,
                        expansion.newChunkStart,
                        expansion.newChunkEnd,
                        effectiveSourcePath,
                        config,
                        selectedEncoding.value
                    );
                    if (!stateMachine.isCurrent(ticket.generation)) return false;
                    chunkLines = (res.data?.lines || []).map((text, idx) => ({
                        line: expansion.newChunkStart + idx,
                        text: text
                    }));
                    windowStrategy.rememberChunk(expansion.newChunkStart, expansion.newChunkEnd, chunkLines);
                }

                // 2. 竞态校验：切换文件 / 新请求发起后，旧响应一律丢弃
                if (!stateMachine.isCurrent(ticket.generation)) {
                    console.info('[Reader] 丢弃过期的分块响应, generation =', ticket.generation);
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
                const prevWindowStart = windowStartLine.value;
                const prevEndLine = windowEndLine.value;
                const isPagedMode = paginationMode.value === 'paged';
                const isLineBased = ReaderStrategyFactory.isLineBasedMode(viewerMode.value) && !isPagedMode;
                const prevMdScrollHeight = (!isLineBased && !isPagedMode && markdownContainerRef.value) ? markdownContainerRef.value.scrollHeight : 0;
                const anchor = isLineBased ? viewerAdapter.captureAnchor() : null;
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
                    let scrolled = false;
                    if (isLineBased) {
                        const newIndex = findReflowedLineIndex(displayLines.value, firstNewLine);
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
                    } else if (paginationMode.value === 'paged') {
                        await nextTick();
                        measurePagedLayout({ targetPage: direction === 'next' ? 0 : 'last' });
                        scrolled = true;
                    } else if (viewerMode.value === ViewerMode.MARKDOWN) {
                        const container = markdownContainerRef.value || document;
                        const el = ReaderSearchEngine.findNearestMarkdownAnchor(container, firstNewLine);
                        if (el) {
                            el.scrollIntoView({ behavior: 'auto', block: 'start' });
                            scrolled = true;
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
                    if (isLineBased) {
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
                    } else if (isPagedMode) {
                        await nextTick();
                        measurePagedLayout({ targetPage: direction === 'next' ? 0 : 'last' });
                    } else if (markdownContainerRef.value) {
                        if (direction === 'prev') {
                            const delta = markdownContainerRef.value.scrollHeight - prevMdScrollHeight;
                            if (delta > 0) {
                                markdownContainerRef.value.scrollTop += delta;
                            }
                        } else if (direction === 'next' && trimmed.startLine > prevWindowStart) {
                            // 顶部发生裁剪时重新锚定原窗口末尾行，让新加载内容留在视口下方等待阅读
                            const anchorEl = ReaderSearchEngine.findNearestMarkdownAnchor(markdownContainerRef.value, prevEndLine);
                            if (anchorEl) {
                                anchorEl.scrollIntoView({ behavior: 'auto', block: 'end' });
                            }
                        }
                    }
                    lastLoadedHint.value = loadedHint;
                    if (!auto) {
                        message.success(`已向上扩充至第 ${trimmed.startLine} 行（视口已保持）`);
                    }
                }

                stateMachine.finishExpansion();
                attachViewportSentinel();
                syncReadingProgressFromViewport(viewportSentinel.getMetrics(), { force: true });
                return true;
            } catch (err) {
                if (!stateMachine.isCurrent(ticket.generation)) return false;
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
                if (ticket.generation === stateMachine.generation) {
                    loadingMore.value = false;
                    loadMoreDirection.value = '';
                }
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
            const path = currentPath.value;
            const request = currentDocument.value ? documentLoad : null;
            const cacheKey = JSON.stringify([path, start, end]);
            if (prefetchInFlight.has(cacheKey)) return;
            prefetchInFlight.add(cacheKey);
            try {
                const sourcePath = (currentSource.value && (currentSource.value.startsWith('/') || currentSource.value.includes(':/') || currentSource.value.includes(':\\'))) ? currentSource.value : '';
                const res = await readCurrentRange(path, start, end, sourcePath,
                    request ? { signal: request.signal } : {}, selectedEncoding.value);
                if (request?.signal.aborted || path !== currentPath.value) return;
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

        const handleMarkdownScroll = () => {
            const el = markdownContainerRef.value;
            if (!el) return;
            try {
                viewportSentinel.evaluate();
                const base = {
                    distanceFromEnd: Math.max(0, el.scrollHeight - (el.scrollTop + el.clientHeight)),
                    scrollTop: el.scrollTop,
                    windowStart: windowStartLine.value,
                    windowEnd: windowEndLine.value,
                    totalLines: totalLines.value
                };
                if (shouldPrefetch({ ...base, direction: 'next' })) prefetchChunk('next');
                if (shouldPrefetch({ ...base, direction: 'prev' })) prefetchChunk('prev');
            } catch (err) {
                console.debug('[Reader] Markdown 视口检测跳过:', err?.message);
            }
        };

        // watch(immediate) 与 onMounted 会先后触发 loadFile；去重避免重复请求
        // 导致状态机在 LOADING / READY 之间抖动，进而使扩充 guard 被误拒。
        let activeLoadKey = '';
        let lastLoadStartAt = 0;

        // 核心加载函数 (自适应双轨分级管道)
        const loadFile = async (path, source = '', targetLineNum = 1, highlight = '', isRegex = false, targetHeading = '', document = null) => {
            if (!path) return;
            const cleanSource = (source && source !== path) ? source : '';
            const cleanHeading = String(targetHeading || '').trim();
            const requestKey = `${path}|${cleanSource}|${targetLineNum}|${highlight}|${Boolean(isRegex)}|${cleanHeading}`;
            if (activeLoadKey === requestKey &&
                (loading.value || Date.now() - lastLoadStartAt < 1500)) {
                return;
            }
            activeLoadKey = requestKey;
            lastLoadStartAt = Date.now();
            documentLoad?.abort();
            const request = document ? new AbortController() : null;
            documentLoad = request;

            // 智能路径寻址：若传入为相对路径或文件名，自动探测匹配已配置数据源
            let targetPath = path.replace(/\\/g, '/');
            if (!document && !targetPath.startsWith('/') && !targetPath.includes(':/')) {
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
            } else if (!document && targetPath.startsWith('/') && !targetPath.substring(1).includes('/')) {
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

            if (activeLoadKey !== requestKey) return;
            currentDocument.value = document;
            if (document) siblingFiles.value = [];
            stateMachine.abortPending();
            loadingMore.value = false;
            loadMoreDirection.value = '';
            cancelGlobalStreamingSearch();
            windowStrategy.reset();
            viewportSentinel.disarm();
            tocSyncGuard.reset();

            currentPath.value = targetPath;
            currentSource.value = (cleanSource && cleanSource !== targetPath) ? cleanSource : '';
            fileName.value = document ? '' : currentPath.value.split('/').pop() || '';
            highlightQuery.value = highlight || '';
            isRegexHighlight.value = Boolean(isRegex);
            let resolvedTargetLine = Math.max(1, parseInt(targetLineNum, 10) || 1);
            if (resolvedTargetLine <= 1 && !highlight) {
                const savedLine = document ? null : getReadingProgress(targetPath);
                if (savedLine && savedLine > 1) {
                    resolvedTargetLine = savedLine;
                    message.info(`已恢复上次阅读进度：第 ${savedLine} 行`);
                }
            }
            targetLine.value = resolvedTargetLine;
            selectedLine.value = null;
            lineJumpInput.value = resolvedTargetLine;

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

                selectedEncoding.value = 'auto';
                // 1. 获取文件大纲与元数据 (微秒级 O(1) 内存流式)
                const metaRes = document
                    ? await documentReaderApi.getMetadata(document, selectedEncoding.value, request.signal)
                    : await fileSystemApi.getMetadata(currentPath.value, effectiveSourcePath, selectedEncoding.value);
                if (request?.signal.aborted) return;
                const meta = metaRes.data;
                if (document) fileName.value = meta.name;
                detectedEncodingLabel.value = meta?.detectedEncoding || '';
                textHealthStatus.value = meta?.textHealthStatus || 'Clean';
                encodingDiagnosticReason.value = meta?.diagnosticReason || '';
                totalLines.value = meta?.totalLines || 0;
                fileSizeBytes.value = meta?.sizeBytes || 0;
                isMarkdownFile.value = Boolean(meta?.isMarkdown);
                headings.value = meta?.headings || [];
                if (cleanHeading && headings.value.length > 0 && (parseInt(targetLineNum, 10) || 1) <= 1) {
                    const norm = (s) => String(s || '').trim().replace(/\s+/g, ' ');
                    const targetNorm = norm(cleanHeading);
                    const matchedH = headings.value.find(h => norm(h.title) === targetNorm)
                        || headings.value.find(h => norm(h.title).includes(targetNorm) || targetNorm.includes(norm(h.title)));
                    if (matchedH && matchedH.lineNumber > 0) {
                        targetLine.value = matchedH.lineNumber;
                        lineJumpInput.value = matchedH.lineNumber;
                    }
                }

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
                const tier = meta?.requiresRange ? ReaderTier.STREAMING
                    : ReaderStrategyFactory.resolveTier(fileSizeBytes.value, totalLines.value);
                streamingTier.value = tier;
                const viewerFile = document ? fileName.value : currentPath.value;

                if (tier === ReaderTier.STREAMING) {
                    // 大文件：自动进入流式滑动窗口模式，Markdown 默认走局部窗口渲染模式
                    isStreamingWindow.value = true;
                    const resolvedMode = ReaderStrategyFactory.resolveMode(viewerFile, meta?.isBinary);
                    viewerMode.value = (resolvedMode === ViewerMode.MARKDOWN && !marked) ? ViewerMode.CODE : resolvedMode;
                    await loadStreamingWindow(targetLine.value, true);
                } else {
                    // 小文件：全量加载模式，保留即时 Markdown 富文本与完整行数组
                    viewerMode.value = ReaderStrategyFactory.resolveMode(viewerFile, meta?.isBinary);

                    if (fileSizeBytes.value === 0 && totalLines.value === 0) {
                        fileLines.value = [];
                        rawContent.value = '';
                        renderedHtml.value = '';
                        stateMachine.setReady(0);
                    } else {
                        try {
                            const textRes = document
                                ? await documentReaderApi.readText(document, request.signal)
                                : await fileSystemApi.readText(currentPath.value, effectiveSourcePath);
                            if (request?.signal.aborted) return;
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
                            const explicitTarget = Boolean(highlightQuery.value || (parseInt(targetLineNum, 10) || 1) > 1 || cleanHeading);
                            await scrollToTargetLine(targetLine.value, explicitTarget);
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
                if (request?.signal.aborted || activeLoadKey !== requestKey) return;
                console.error('加载文件失败:', err);
                const msg = err.response?.data?.error || err.message || '加载文档内容失败';
                errorMessage.value = msg;
                stateMachine.setError(msg);
            } finally {
                if (!request?.signal.aborted && activeLoadKey === requestKey) loading.value = false;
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
            const url = currentDocument.value
                ? documentReaderApi.getDownloadUrl(currentDocument.value)
                : fileSystemApi.getDownloadUrl(currentPath.value, effectiveSourcePath);
            window.open(url, '_blank');
        };

        const parseIsRegex = (q) => q?.isRegex === '1' || q?.isRegex === 'true' || q?.isRegex === true;
        const loadRouteFile = (query) => {
            if (typeof query?.kbId === 'string' && typeof query?.documentId === 'string') {
                const { kbId, documentId } = query;
                return loadFile(`kb:/${encodeURIComponent(kbId)}/${encodeURIComponent(documentId)}`, '', 1, '', false, '', { kbId, documentId });
            }
            if (query?.path)
                return loadFile(query.path, query.source || '', query.line || 1, query.highlight || '', parseIsRegex(query), query.heading || '');
        };

        // 监听路由参数变化
        watch(() => route.query, (newQuery) => {
            if (route.name === 'Reader') loadRouteFile(newQuery);
        }, { immediate: true });

        // 键盘快捷键监听：ESC / Ctrl+F / Space / PageDown / PageUp / [ / ]
        const handleKeyDown = (e) => {
            const tag = (e.target?.tagName || '').toLowerCase();
            const inEditable = tag === 'input' || tag === 'textarea' || e.target?.isContentEditable;

            if (e.key === 'Escape') {
                if (findWidgetVisible.value) {
                    findWidgetVisible.value = false;
                    e.preventDefault();
                } else if (isZenMode.value) {
                    isZenMode.value = false;
                    e.preventDefault();
                }
                return;
            }
            if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'f') {
                e.preventDefault();
                toggleFindWidget();
                return;
            }
            if (inEditable) return;

            if (paginationMode.value === 'paged') {
                if (e.key === 'ArrowRight' || e.key === 'PageDown' || (e.key === ' ' && !e.shiftKey)) {
                    e.preventDefault();
                    turnPage(1);
                    return;
                }
                if (e.key === 'ArrowLeft' || e.key === 'PageUp' || (e.key === ' ' && e.shiftKey)) {
                    e.preventDefault();
                    turnPage(-1);
                    return;
                }
            }

            if (e.key === 'PageDown' || (e.key === ' ' && !e.shiftKey)) {
                try {
                    const container = viewerAdapter.getScrollContainer();
                    container.scrollBy({ top: container.clientHeight * 0.85, behavior: 'smooth' });
                    e.preventDefault();
                } catch {}
            } else if (e.key === 'PageUp' || (e.key === ' ' && e.shiftKey)) {
                try {
                    const container = viewerAdapter.getScrollContainer();
                    container.scrollBy({ top: -container.clientHeight * 0.85, behavior: 'smooth' });
                    e.preventDefault();
                } catch {}
            } else if (e.key === '[') {
                jumpAdjacentChapter(-1);
            } else if (e.key === ']') {
                jumpAdjacentChapter(1);
            }
        };

        const handleWindowResize = () => {
            if (paginationMode.value === 'paged') measurePagedLayout({ keepPageRatio: true });
        };

        onMounted(() => {
            window.addEventListener('keydown', handleKeyDown);
            window.addEventListener('resize', handleWindowResize);
            document.addEventListener('fullscreenchange', handleFullscreenChange);
            if (!route.query?.path && !route.query?.documentId) {
                sidebarTab.value = 'sources';
            }
            loadSourceTreeRoots();
        });

        onActivated(() => {
            window.addEventListener('keydown', handleKeyDown);
            window.addEventListener('resize', handleWindowResize);
            document.addEventListener('fullscreenchange', handleFullscreenChange);
            if (route.query?.documentId || (route.query?.path && route.query.path !== currentPath.value)) {
                loadRouteFile(route.query);
            } else {
                nextTick(() => {
                    attachViewportSentinel();
                    if (paginationMode.value === 'paged') measurePagedLayout({ keepPageRatio: true });
                });
            }
        });

        onUnmounted(() => {
            documentLoad?.abort();
            if (pagedProgressTimer) {
                clearTimeout(pagedProgressTimer);
                pagedProgressTimer = null;
                syncPagedProgress();
            }
            window.removeEventListener('keydown', handleKeyDown);
            window.removeEventListener('resize', handleWindowResize);
            document.removeEventListener('fullscreenchange', handleFullscreenChange);
            stateMachine.abortPending();
            viewportSentinel.destroy();
            tocSyncGuard.reset();
        });

        onDeactivated(() => {
            if (!currentDocument.value) return;
            documentLoad?.abort();
            stateMachine.abortPending();
            cancelGlobalStreamingSearch();
            viewportSentinel.disarm();
            activeLoadKey = '';
        });

        const blockHoveredEntityAsStopword = async (entityName) => {
            if (!entityName) return;
            try {
                const groupsRes = await nerCurationApi.getGroups();
                const groups = groupsRes?.data ?? groupsRes;
                const targetGroup = Array.isArray(groups) && groups.length > 0 ? groups[0] : null;
                if (!targetGroup) {
                    router.push('/ner-curation');
                    return;
                }
                await nerCurationApi.upsertRulesBatch([{
                    groupId: targetGroup.id,
                    ruleType: 'stopword',
                    pattern: entityName,
                    priority: 200,
                    isEnabled: true
                }]);
                knownEntities.value = knownEntities.value.filter(e => e.name !== entityName);
                hoveredEntityCard.value = { visible: false, x: 0, y: 0, entity: null };
                message.success(`已屏蔽 "${entityName}"，后续构图与阅读器标注将不再高亮`);
            } catch (e) {
                message.error('屏蔽失败: ' + (e?.message || e));
            }
        };
        const openNerCuration = () => router.push('/ner-curation');

        const __returned__ = {
            blockHoveredEntityAsStopword, openNerCuration,
            themeVars, wrapLines, isMobile, lineTextStyle, lineGutterBaseStyle, lineRowBaseStyle, getLineSegments,
            virtualListRef, markdownContainerRef, currentPath, currentSource, fileName, totalLines, fileSizeBytes,
            isMarkdownFile, viewerMode, targetLine, selectedLine, highlightQuery, isRegexHighlight, lineJumpInput,
            isLinePulsing, loading, errorMessage, fileLines, rawContent, renderedHtml, displayMarkdownHtml,
            headings, activeHeadingIndex, visibleTocHeadings, tocHitHeatmap, tocFilterHitsOnly, siblingFiles, sidebarTab, sidebarCollapsed, mobileDrawerVisible, breadcrumbParts,
            sourceTreeData, sourceTreeLoading, sourceTreeError, sourceTreeFilterQuery, sourceTreeExpandedKeys,
            sourceTreeFindResults, sourceTreeFindLoading, loadSourceTreeRoots, handleSourceTreeLoad,
            sourceTreeNodeProps, handleSourceTreeDeepFind, openSourceTreeFile,
            formatBytes, scrollToTargetLine, handleJumpInputSubmit, handleTOCClick,
            handleSelectSibling, loadFile, handleGoBack, handleDownload,
            isStreamingWindow, windowStartLine, windowEndLine, loadingMore,
            loadMoreDirection, handleLoadMore, handleVirtualScroll, handleMarkdownScroll,
            autoLoadEnabled, lastLoadedHint, windowMaxLines, streamingBarCollapsed, toggleStreamingBar,
            paginationMode, pagedOuterRef, pagedViewportRef, pagedInnerRef, pagedPageWidth, pagedGap,
            currentPageIndex, totalWindowPages, turnPage, handlePagedClick,
            pageJumpInput, pageJumpPopoverShow, handlePageJumpSubmit, jumpToFirstPage, jumpToLastPage,
            handlePagedTouchStart, handlePagedTouchMove, handlePagedTouchEnd,
            handlePagedMouseDown, handlePagedMouseMove, handlePagedMouseUp, handlePagedWheel,
            selectReaderLine, handleMarkdownClick,
            isZenMode, isOsFullscreen, zenHeaderHovered, zenPillExpanded, zenPillHovered, toggleZenMode, toggleOsFullscreen,
            showLineNumbers, readingWidth, readingTheme, readingFont, readerLineHeight,
            readingWidthStyle, readingThemeStyle, readingFontFamily, READING_THEME_PRESETS,
            reflowMode, reflowState, displayLines, isLineInItemRange,
            readingProgressPercent, jumpAdjacentChapter,
            findWidgetVisible, toggleFindWidget, findQuery, findIsRegex, findHits, activeHitIndex,
            globalSearchTruncated, hitJumpPopoverShow, hitJumpIndexInput, hitJumpLineInput,
            jumpToHitIndex, handleHitJumpByIndex, handleHitJumpByLine, jumpToHitNearCurrentLine,
            executeFindSearch, handleFindNext, handleFindPrev, handleFindClose,
            globalSearching, handleGlobalStreamingSearch,
            semanticQuery, semanticSearching, semanticHits, handleSemanticSearch, handleSemanticHitClick,
            nerEnabled, nerLoading, knownEntities, searchEntityInDocument, openEntityInGraph,
            entityHoverDetails, hoveredEntityCard, ensureEntityHoverDetails,
            handleMarkdownEntityMouseOver, handleMarkdownEntityMouseOut, cancelEntityHoverClose, scheduleEntityHoverClose,
            readerFontSize, adjustFontSize,
            selectedEncoding, detectedEncodingLabel, textHealthStatus, encodingDiagnosticReason, encodingOptions, handleEncodingChange,
            desktopSourceScrollRef, desktopTocScrollRef, mobileSourceScrollRef, mobileTocScrollRef,
            onSourceTreeScroll, onTocScroll,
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
      background: isZenMode ? readingThemeStyle.background : themeVars.bodyColor,
      padding: isZenMode ? '0' : '0'
    }"
  >
    <!-- 顶部工作台操作与状态栏（沉浸模式下默认彻底隐藏，仅通过胶囊「顶栏」按钮受控呼出；移动端自动收敛为单行） -->
    <n-card
      v-if="!isZenMode || zenHeaderHovered"
      size="small"
      style="flex-shrink: 0"
      :content-style="isMobile ? 'padding: 6px 8px' : undefined"
    >
      <!-- 移动端单行精简顶栏 -->
      <div v-if="isMobile" style="display: flex; align-items: center; justify-content: space-between; gap: 6px; flex-wrap: nowrap">
        <div style="display: flex; align-items: center; gap: 6px; min-width: 0; flex: 1">
          <n-button size="tiny" secondary @click="handleGoBack" style="flex-shrink: 0">←</n-button>
          <n-text strong style="font-size: 13px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis">
            {{ fileName || '阅读器' }}
          </n-text>
        </div>
        <div style="display: flex; align-items: center; gap: 4px; flex-shrink: 0">
          <n-button size="tiny" :type="findWidgetVisible ? 'primary' : 'default'" secondary @click="toggleFindWidget">
            <template #icon><n-icon :component="SearchOutline" /></template>
          </n-button>
          <n-button size="tiny" :type="isZenMode ? 'warning' : 'default'" secondary @click="toggleZenMode">
            {{ isZenMode ? '退出' : '沉浸' }}
          </n-button>
          <n-button size="tiny" type="primary" secondary @click="mobileDrawerVisible = true">
            大纲
          </n-button>
          <n-popover trigger="click" placement="bottom-end">
            <template #trigger>
              <n-button size="tiny" secondary>更多 ⚙</n-button>
            </template>
            <div style="width: 240px; display: flex; flex-direction: column; gap: 10px; font-size: 12px; padding: 4px">
              <div style="display: flex; flex-wrap: wrap; gap: 4px">
                <n-tag v-if="currentSource" size="tiny" type="info" :bordered="false">{{ currentSource }}</n-tag>
                <n-tag size="tiny" round>{{ totalLines }} 行</n-tag>
                <n-tag size="tiny" :bordered="false">{{ formatBytes(fileSizeBytes) }}</n-tag>
              </div>
              <div style="display: flex; align-items: center; gap: 6px">
                <span>跳转行:</span>
                <n-input-number
                  v-model:value="lineJumpInput"
                  :min="1"
                  :max="totalLines || 1"
                  :show-button="false"
                  size="small"
                  style="width: 72px"
                  @keydown.enter="handleJumpInputSubmit"
                />
                <n-button size="tiny" type="primary" secondary style="height: 28px" @click="handleJumpInputSubmit">前往</n-button>
              </div>
              <div v-if="viewerMode !== 'binary'" style="display: flex; justify-content: space-between; align-items: center">
                <span>翻页方式</span>
                <n-radio-group v-model:value="paginationMode" size="tiny">
                  <n-radio-button value="scroll" label="滚动" />
                  <n-radio-button value="paged" label="翻页" />
                </n-radio-group>
              </div>
              <div v-if="isMarkdownFile" style="display: flex; justify-content: space-between; align-items: center">
                <span>阅读模式</span>
                <n-radio-group v-model:value="viewerMode" size="tiny">
                  <n-radio-button value="code" label="源码" />
                  <n-radio-button value="markdown" label="渲染" />
                </n-radio-group>
              </div>
              <div style="display: flex; justify-content: space-between; align-items: center">
                <span>实体标注</span>
                <n-switch v-model:value="nerEnabled" size="small" />
              </div>
              <div v-if="viewerMode === 'code' || viewerMode === 'text'" style="display: flex; justify-content: space-between; align-items: center">
                <span>显示行号</span>
                <n-switch v-model:value="showLineNumbers" size="small" />
              </div>
              <div style="display: flex; justify-content: space-between; align-items: center">
                <span>自动折行</span>
                <n-switch v-model:value="wrapLines" size="small" />
              </div>
              <div v-if="viewerMode === 'code' || viewerMode === 'text'" style="display: flex; justify-content: space-between; align-items: center">
                <span>字号 ({{ readerFontSize }}px)</span>
                <n-space :size="4">
                  <n-button size="tiny" secondary @click="adjustFontSize(-1)" :disabled="readerFontSize <= 12">A-</n-button>
                  <n-button size="tiny" secondary @click="adjustFontSize(1)" :disabled="readerFontSize >= 24">A+</n-button>
                </n-space>
              </div>
              <div v-if="isStreamingWindow" style="display: flex; justify-content: space-between; align-items: center; gap: 6px">
                <span>窗口上限</span>
                <n-radio-group v-model:value="windowMaxLines" size="tiny">
                  <n-radio-button :value="1000" label="1k" />
                  <n-radio-button :value="2000" label="2k" />
                  <n-radio-button :value="4000" label="4k" />
                  <n-radio-button :value="8000" label="8k" />
                </n-radio-group>
              </div>
              <n-button size="tiny" secondary block @click="handleDownload" :disabled="!currentPath">
                下载原文件
              </n-button>
            </div>
          </n-popover>
        </div>
      </div>

      <!-- 桌面端完整工作台顶栏 -->
      <div v-else style="display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 8px">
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
          <n-tag v-if="detectedEncodingLabel" size="small" :type="textHealthStatus === 'Garbled' ? 'error' : (textHealthStatus === 'Suspect' ? 'warning' : (textHealthStatus === 'Repaired' ? 'success' : 'default'))" :bordered="false">{{ detectedEncodingLabel }}</n-tag>
          <n-tag v-if="isStreamingWindow" size="small" type="warning" round>大文件流式模式</n-tag>
        </n-space>

        <!-- 行定位控制与视图切换 -->
        <n-space align="center" :size="8">
          <!-- 搜索浮窗切换 -->
          <n-button size="small" :type="findWidgetVisible ? 'primary' : 'default'" secondary @click="toggleFindWidget">
            <template #icon><n-icon :component="SearchOutline" /></template>
            搜索
          </n-button>

          <!-- 行号快速跳转（隐藏步进按钮防止数字被挤压） -->
          <n-space align="center" :size="4">
            <n-text depth="3" style="font-size: 13px">跳转行:</n-text>
            <n-input-number
              v-model:value="lineJumpInput"
              :min="1"
              :max="totalLines || 1"
              :show-button="false"
              size="small"
              style="width: 72px"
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
            <n-button size="tiny" secondary @click="adjustFontSize(1)" :disabled="readerFontSize >= 24">A+</n-button>
          </n-space>

          <!-- 行号显示开关 -->
          <n-switch v-if="viewerMode === 'code' || viewerMode === 'text'" v-model:value="showLineNumbers" size="small">
            <template #checked>行号</template>
            <template #unchecked>无行号</template>
          </n-switch>

          <!-- 自动换行切换 -->
          <n-space align="center" :size="4">
            <n-switch v-model:value="wrapLines" size="small">
              <template #checked>折行</template>
              <template #unchecked>不折行</template>
            </n-switch>
          </n-space>

          <!-- 模式切换: 代码源码 / Markdown 富文本（大文件支持窗口局部渲染） -->
          <n-radio-group v-if="isMarkdownFile" v-model:value="viewerMode" size="small">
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

          <!-- 侧边栏折叠/展开 -->
          <n-button size="small" secondary @click="sidebarCollapsed = !sidebarCollapsed">
            {{ sidebarCollapsed ? '展开目录' : '收起目录' }}
          </n-button>

          <!-- 翻页方式切换 -->
          <n-radio-group v-if="viewerMode !== 'binary'" v-model:value="paginationMode" size="small">
            <n-radio-button value="scroll" label="滚动" />
            <n-radio-button value="paged" label="翻页" />
          </n-radio-group>

          <!-- 编码切换 -->
          <n-select
            v-if="viewerMode !== 'binary'"
            :value="selectedEncoding"
            :options="encodingOptions"
            size="small"
            style="width: 145px"
            @update:value="handleEncodingChange"
          />

          <!-- 下载文件 -->
          <n-button size="small" text @click="handleDownload" :disabled="!currentPath">
            <template #icon><n-icon :component="OpenOutline" /></template>
            下载
          </n-button>
        </n-space>
      </div>
    </n-card>

    <!-- 乱码/编码诊断提示条 -->
    <n-alert
      v-if="viewerMode !== 'binary' && (textHealthStatus === 'Suspect' || textHealthStatus === 'Garbled' || textHealthStatus === 'Repaired')"
      :type="textHealthStatus === 'Repaired' ? 'success' : (textHealthStatus === 'Garbled' ? 'error' : 'warning')"
      size="small"
      style="margin-bottom: 6px"
      closable
    >
      <div style="display: flex; align-items: center; justify-content: space-between; flex-wrap: wrap; gap: 8px">
        <span>{{ encodingDiagnosticReason || ('当前编码 ' + (detectedEncodingLabel || 'UTF-8') + ' 状态：' + textHealthStatus) }}</span>
        <n-space v-if="textHealthStatus !== 'Repaired'" :size="6">
          <n-button size="tiny" type="primary" secondary @click="handleEncodingChange('repair-mojibake')">尝试修复双重乱码</n-button>
          <n-button size="tiny" secondary @click="handleEncodingChange('gb18030')">切换 GB18030</n-button>
          <n-button size="tiny" secondary @click="handleEncodingChange('big5')">切换 Big5</n-button>
        </n-space>
      </div>
    </n-alert>

    <!-- 浮动搜索栏 (Find Widget) -->
    <div
      v-if="findWidgetVisible"
      :style="{
        display: 'flex',
        alignItems: 'center',
        flexWrap: 'wrap',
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
        style="width: 240px; min-width: 140px; max-width: 100%; flex: 1 1 160px"
        @keydown.enter="handleFindNext"
        @update:value="executeFindSearch"
      />
      <n-switch v-model:value="findIsRegex" size="small" @update:value="executeFindSearch">
        <template #checked>正则</template>
        <template #unchecked>正则</template>
      </n-switch>
      <n-popover v-if="findHits.length > 0" v-model:show="hitJumpPopoverShow" trigger="click" placement="bottom">
        <template #trigger>
          <n-button size="tiny" quaternary style="font-size: 12px; min-width: 72px; padding: 0 6px" title="点击快速跳转指定命中或按行定位">
            {{ activeHitIndex + 1 }} / {{ findHits.length }} ▾
          </n-button>
        </template>
        <div style="display: flex; flex-direction: column; gap: 8px; width: 236px; font-size: 12px">
          <div style="display: flex; align-items: center; gap: 6px">
            <span style="width: 52px; opacity: 0.75">按序号</span>
            <n-input-number
              v-model:value="hitJumpIndexInput"
              :min="1"
              :max="findHits.length"
              :show-button="false"
              size="tiny"
              style="flex: 1"
              @keydown.enter="handleHitJumpByIndex"
            />
            <n-button size="tiny" type="primary" secondary @click="handleHitJumpByIndex">跳至</n-button>
          </div>
          <div style="display: flex; align-items: center; gap: 6px">
            <span style="width: 52px; opacity: 0.75">按行号</span>
            <n-input-number
              v-model:value="hitJumpLineInput"
              :min="1"
              :max="totalLines || 9999999"
              :show-button="false"
              size="tiny"
              style="flex: 1"
              @keydown.enter="handleHitJumpByLine"
            />
            <n-button size="tiny" secondary @click="handleHitJumpByLine">定位</n-button>
          </div>
          <div style="display: flex; gap: 6px; justify-content: space-between; padding-top: 2px; border-top: 1px solid rgba(128,128,128,0.16)">
            <n-button size="tiny" quaternary @click="hitJumpPopoverShow = false; jumpToHitIndex(0)">首条</n-button>
            <n-button size="tiny" quaternary type="info" @click="jumpToHitNearCurrentLine">当前附近</n-button>
            <n-button size="tiny" quaternary @click="hitJumpPopoverShow = false; jumpToHitIndex(findHits.length - 1)">末条</n-button>
          </div>
        </div>
      </n-popover>
      <n-text v-else depth="3" style="font-size: 12px; min-width: 56px">
        {{ findQuery ? '无结果' : '' }}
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
      <!-- 桌面端左侧边栏 (目录大纲与同级文件与语义检索；沉浸模式下自动隐藏) -->
      <n-card
        v-if="!sidebarCollapsed && !isMobile && !isZenMode"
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
          <n-tab-pane name="sources" tab="源目录">
            <div style="display: flex; flex-direction: column; gap: 6px; height: calc(100dvh - 240px)">
              <div style="display: flex; align-items: center; gap: 4px; flex-shrink: 0">
                <n-input
                  v-model:value="sourceTreeFilterQuery"
                  size="tiny"
                  clearable
                  placeholder="过滤文件名 (回车穿透查找)"
                  @keydown.enter="handleSourceTreeDeepFind"
                  @clear="sourceTreeFindResults = []"
                />
                <n-button size="tiny" secondary :loading="sourceTreeFindLoading" @click="handleSourceTreeDeepFind" title="穿透未展开目录查找">
                  找文件
                </n-button>
                <n-button size="tiny" quaternary :loading="sourceTreeLoading" @click="loadSourceTreeRoots(true)" title="刷新源目录">
                  ↻
                </n-button>
              </div>
              <n-alert v-if="sourceTreeError" type="error" :bordered="false" style="font-size: 11px; padding: 4px 8px">
                {{ sourceTreeError }}
              </n-alert>
              <div v-if="sourceTreeFindResults.length > 0" style="max-height: 150px; overflow-y: auto; border: 1px solid rgba(128,128,128,0.2); border-radius: 4px; padding: 4px; flex-shrink: 0">
                <div style="display: flex; justify-content: space-between; align-items: center; font-size: 11px; opacity: 0.7; padding: 0 4px 4px">
                  <span>穿透匹配 ({{ sourceTreeFindResults.length }})</span>
                  <n-button size="tiny" quaternary @click="sourceTreeFindResults = []">清除</n-button>
                </div>
                <div
                  v-for="(fpath, fIdx) in sourceTreeFindResults"
                  :key="fIdx"
                  style="padding: 3px 6px; border-radius: 4px; cursor: pointer; font-size: 11.5px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis"
                  :title="fpath"
                  @click="openSourceTreeFile(fpath)"
                >
                  📄 {{ fpath }}
                </div>
              </div>
              <div ref="desktopSourceScrollRef" @scroll="onSourceTreeScroll" style="flex: 1; min-height: 0; overflow-y: auto; padding-right: 2px">
                <n-spin :show="sourceTreeLoading" size="small">
                  <n-empty v-if="!sourceTreeLoading && sourceTreeData.length === 0" description="暂无可用数据源" size="small" style="margin-top: 30px" />
                  <n-tree
                    v-else
                    block-line
                    selectable
                    :data="sourceTreeData"
                    :pattern="sourceTreeFilterQuery"
                    :show-irrelevant-nodes="false"
                    :selected-keys="currentPath ? [currentPath] : []"
                    v-model:expanded-keys="sourceTreeExpandedKeys"
                    :on-load="handleSourceTreeLoad"
                    :node-props="sourceTreeNodeProps"
                    style="font-size: 12px"
                  />
                </n-spin>
              </div>
            </div>
          </n-tab-pane>
          <n-tab-pane name="toc" tab="大纲 (TOC)">
            <div v-if="findHits.length > 0 && tocHitHeatmap.hitChapterCount > 0" style="display: flex; align-items: center; justify-content: space-between; gap: 6px; padding: 2px 4px 6px; font-size: 11px">
              <n-tag size="tiny" type="warning" :bordered="false">
                {{ tocHitHeatmap.hitChapterCount }} 章命中 · {{ tocHitHeatmap.totalOccurrences }} 处{{ globalSearchTruncated ? '（前2万行）' : '' }}
              </n-tag>
              <n-button
                size="tiny"
                :type="tocFilterHitsOnly ? 'warning' : 'default'"
                secondary
                @click="tocFilterHitsOnly = !tocFilterHitsOnly"
              >
                {{ tocFilterHitsOnly ? '显示全部' : '仅命中章' }}
              </n-button>
            </div>
            <div ref="desktopTocScrollRef" @scroll="onTocScroll" :style="{ overflowY: 'auto', height: (findHits.length > 0 && tocHitHeatmap.hitChapterCount > 0) ? 'calc(100dvh - 270px)' : 'calc(100dvh - 240px)', paddingRight: '4px' }">
              <n-empty v-if="headings.length === 0" description="本文档无层级大纲" size="small" style="margin-top: 30px" />
              <div v-else style="display: flex; flex-direction: column; gap: 4px">
                <div
                  v-for="item in visibleTocHeadings"
                  :key="item.origIdx"
                  :data-toc-idx="item.origIdx"
                  :style="{
                    padding: '4px 8px',
                    paddingLeft: Math.min(28, (item.heading.level - 1) * 12 + 6) + 'px',
                    borderRadius: '4px',
                    cursor: 'pointer',
                    fontSize: '12px',
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'space-between',
                    gap: '6px',
                    background: item.origIdx === activeHeadingIndex
                      ? 'rgba(24, 160, 88, 0.14)'
                      : (item.hitStat ? 'rgba(240, 160, 32, 0.08)' : 'transparent'),
                    borderLeft: item.hitStat && item.origIdx !== activeHeadingIndex ? '2px solid rgba(240, 160, 32, 0.7)' : '2px solid transparent',
                    fontWeight: item.origIdx === activeHeadingIndex ? 600 : (item.hitStat ? 500 : 400),
                    color: item.origIdx === activeHeadingIndex ? '#18a058' : 'inherit'
                  }"
                  @click="handleTOCClick(item.heading)"
                  :title="item.heading.title + ' (第 ' + item.heading.lineNumber + ' 行)'"
                >
                  <div style="min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap">
                    <span style="opacity: 0.6; font-size: 11px; margin-right: 4px">L{{ item.heading.lineNumber }}</span>
                    <span>{{ item.heading.title }}</span>
                  </div>
                  <n-tag
                    v-if="item.hitStat"
                    size="tiny"
                    type="warning"
                    :bordered="false"
                    style="flex-shrink: 0; cursor: pointer"
                    :title="'本章命中 ' + item.hitStat.hitOccurrences + ' 处（' + item.hitStat.hitLines + ' 行），点击跳至首条命中'"
                    @click.stop="jumpToHitIndex(item.hitStat.firstHitIndex)"
                  >
                    {{ item.hitStat.hitOccurrences }}
                  </n-tag>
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

      <!-- 侧边目录与检索抽屉 (移动端 & 沉浸模式通用) -->
      <n-drawer v-model:show="mobileDrawerVisible" placement="right" :width="isMobile ? '85%' : 360">
        <n-drawer-content title="文档目录与检索" closable>
          <n-tabs v-model:value="sidebarTab" size="small" justify-content="space-evenly">
            <n-tab-pane name="sources" tab="源目录">
              <div style="display: flex; flex-direction: column; gap: 8px; height: 100%">
                <div style="display: flex; align-items: center; gap: 4px; flex-shrink: 0">
                  <n-input
                    v-model:value="sourceTreeFilterQuery"
                    size="small"
                    clearable
                    placeholder="过滤文件名..."
                    @keydown.enter="handleSourceTreeDeepFind"
                    @clear="sourceTreeFindResults = []"
                  />
                  <n-button size="small" secondary :loading="sourceTreeFindLoading" @click="handleSourceTreeDeepFind">找文件</n-button>
                </div>
                <div v-if="sourceTreeFindResults.length > 0" style="max-height: 150px; overflow-y: auto; border: 1px solid rgba(128,128,128,0.2); border-radius: 4px; padding: 4px; flex-shrink: 0">
                  <div
                    v-for="(fpath, fIdx) in sourceTreeFindResults"
                    :key="fIdx"
                    style="padding: 4px 6px; border-radius: 4px; cursor: pointer; font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis"
                    @click="openSourceTreeFile(fpath)"
                  >
                    📄 {{ fpath }}
                  </div>
                </div>
                <div ref="mobileSourceScrollRef" @scroll="onSourceTreeScroll" style="flex: 1; min-height: 0; overflow-y: auto">
                  <n-tree
                    block-line
                    selectable
                    :data="sourceTreeData"
                    :pattern="sourceTreeFilterQuery"
                    :show-irrelevant-nodes="false"
                    :selected-keys="currentPath ? [currentPath] : []"
                    v-model:expanded-keys="sourceTreeExpandedKeys"
                    :on-load="handleSourceTreeLoad"
                    :node-props="sourceTreeNodeProps"
                    style="font-size: 13px"
                  />
                </div>
              </div>
            </n-tab-pane>
            <n-tab-pane name="toc" tab="大纲 (TOC)">
              <div v-if="findHits.length > 0 && tocHitHeatmap.hitChapterCount > 0" style="display: flex; align-items: center; justify-content: space-between; gap: 6px; padding: 2px 4px 8px; font-size: 12px">
                <n-tag size="small" type="warning" :bordered="false">
                  {{ tocHitHeatmap.hitChapterCount }} 章命中 · {{ tocHitHeatmap.totalOccurrences }} 处{{ globalSearchTruncated ? '（前2万行）' : '' }}
                </n-tag>
                <n-button
                  size="small"
                  :type="tocFilterHitsOnly ? 'warning' : 'default'"
                  secondary
                  @click="tocFilterHitsOnly = !tocFilterHitsOnly"
                >
                  {{ tocFilterHitsOnly ? '显示全部' : '仅命中章' }}
                </n-button>
              </div>
              <div ref="mobileTocScrollRef" @scroll="onTocScroll" :style="{ overflowY: 'auto', height: (findHits.length > 0 && tocHitHeatmap.hitChapterCount > 0) ? 'calc(100% - 38px)' : '100%', paddingRight: '4px' }">
                <n-empty v-if="headings.length === 0" description="本文档无层级大纲" size="small" />
                <div v-else style="display: flex; flex-direction: column; gap: 4px">
                  <div
                    v-for="item in visibleTocHeadings"
                    :key="item.origIdx"
                    :data-toc-idx="item.origIdx"
                    :style="{
                      padding: '8px',
                      paddingLeft: Math.min(28, (item.heading.level - 1) * 12 + 8) + 'px',
                      borderRadius: '4px',
                      cursor: 'pointer',
                      fontSize: '13px',
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'space-between',
                      gap: '6px',
                      background: item.origIdx === activeHeadingIndex
                        ? 'rgba(24, 160, 88, 0.14)'
                        : (item.hitStat ? 'rgba(240, 160, 32, 0.08)' : 'transparent'),
                      fontWeight: item.origIdx === activeHeadingIndex ? 600 : (item.hitStat ? 500 : 400),
                      color: item.origIdx === activeHeadingIndex ? '#18a058' : 'inherit'
                    }"
                    @click="handleTOCClick(item.heading); mobileDrawerVisible = false"
                  >
                    <div style="min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap">
                      <span style="opacity: 0.6; font-size: 12px; margin-right: 6px">L{{ item.heading.lineNumber }}</span>
                      <span>{{ item.heading.title }}</span>
                    </div>
                    <n-tag
                      v-if="item.hitStat"
                      size="tiny"
                      type="warning"
                      :bordered="false"
                      style="flex-shrink: 0"
                      @click.stop="jumpToHitIndex(item.hitStat.firstHitIndex); mobileDrawerVisible = false"
                    >
                      {{ item.hitStat.hitOccurrences }}
                    </n-tag>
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
          <!-- 大文件流式窗口动态工具栏（支持桌面端精简折叠单行；沉浸模式下隐藏；移动端单行紧凑展示） -->
          <div
            v-if="isStreamingWindow && (!isZenMode || zenHeaderHovered)"
            :style="{
              background: 'rgba(32, 128, 240, 0.08)',
              borderBottom: '1px solid rgba(32, 128, 240, 0.2)',
              padding: (isMobile || streamingBarCollapsed) ? '4px 12px' : '6px 14px',
              display: 'flex',
              alignItems: 'center',
              justifyContent: 'space-between',
              gap: '8px',
              fontSize: '12px',
              flexShrink: 0
            }"
          >
            <template v-if="isMobile">
              <n-text depth="2" style="font-size: 11px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis">
                流式 <b>{{ windowStartLine }}~{{ windowEndLine }}</b>/{{ totalLines }}行
              </n-text>
              <n-space align="center" :size="4" :wrap="false" style="flex-shrink: 0">
                <n-switch v-model:value="autoLoadEnabled" size="small" title="自动续读" />
                <n-button size="tiny" secondary :disabled="windowStartLine <= 1 || loadingMore" :loading="loadingMore && loadMoreDirection === 'prev'" @click="handleLoadMore('prev')">↑</n-button>
                <n-button size="tiny" secondary :disabled="windowEndLine >= totalLines || loadingMore" :loading="loadingMore && loadMoreDirection === 'next'" @click="handleLoadMore('next')">↓</n-button>
              </n-space>
            </template>
            <template v-else-if="streamingBarCollapsed">
              <div style="display: flex; align-items: center; gap: 8px; min-width: 0">
                <n-tag size="tiny" type="info" round>流式</n-tag>
                <n-text depth="2" style="font-size: 12px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis">
                  <b>{{ windowStartLine }}~{{ windowEndLine }}</b> / {{ totalLines }} 行 ({{ formatBytes(fileSizeBytes) }})
                </n-text>
              </div>
              <div style="display: flex; align-items: center; gap: 6px; flex-shrink: 0">
                <n-button
                  size="tiny"
                  secondary
                  title="向上扩充 500 行"
                  :disabled="windowStartLine <= 1 || loadingMore"
                  :loading="loadingMore && loadMoreDirection === 'prev'"
                  @click="handleLoadMore('prev')"
                >↑</n-button>
                <n-button
                  size="tiny"
                  secondary
                  title="向下扩充 500 行"
                  :disabled="windowEndLine >= totalLines || loadingMore"
                  :loading="loadingMore && loadMoreDirection === 'next'"
                  @click="handleLoadMore('next')"
                >↓</n-button>
                <n-button size="tiny" quaternary @click="toggleStreamingBar" title="展开流式窗口控制">
                  展开 ▾
                </n-button>
              </div>
            </template>
            <template v-else>
              <n-space align="center" :size="8">
                <n-tag size="small" type="info" round>流式窗口</n-tag>
                <n-text depth="2">
                  已载入第 <b>{{ windowStartLine }}</b> ~ <b>{{ windowEndLine }}</b> 行（共 {{ totalLines }} 行 / {{ formatBytes(fileSizeBytes) }}）
                </n-text>
                <n-tag v-if="lastLoadedHint" size="tiny" type="success" :bordered="false">
                  最近载入 {{ lastLoadedHint }}
                </n-tag>
                <n-tag v-if="isMarkdownFile && viewerMode === 'markdown'" size="tiny" type="info" :bordered="false">
                  窗口局部富文本渲染
                </n-tag>
              </n-space>
              <n-space align="center" :size="8">
                <n-text depth="3" style="font-size: 12px">窗口上限</n-text>
                <n-radio-group v-model:value="windowMaxLines" size="tiny">
                  <n-radio-button :value="1000" label="1k" />
                  <n-radio-button :value="2000" label="2k" />
                  <n-radio-button :value="4000" label="4k" />
                  <n-radio-button :value="8000" label="8k" />
                </n-radio-group>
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
                <n-button size="tiny" quaternary @click="toggleStreamingBar" title="折叠为精简单行">
                  收起 ▴
                </n-button>
              </n-space>
            </template>
          </div>

          <!-- 空状态 -->
          <div v-if="!currentPath && !loading" style="display: flex; align-items: center; justify-content: center; height: 100%">
            <n-empty description="请从左侧「源目录」点选文档，或从文本搜索 / 源管理进入阅读" />
          </div>

          <!-- 仿真整屏翻页模式（CSS Multi-column 自适应排页，支持点击左右热区/键盘/流式跨块翻页） -->
          <div
            v-else-if="paginationMode === 'paged' && viewerMode !== 'binary'"
            ref="pagedOuterRef"
            @click="handlePagedClick"
            @mouseover="handleMarkdownEntityMouseOver"
            @mouseout="handleMarkdownEntityMouseOut"
            @touchstart.passive="handlePagedTouchStart"
            @touchmove="handlePagedTouchMove"
            @touchend="handlePagedTouchEnd"
            @mousedown="handlePagedMouseDown"
            @mousemove="handlePagedMouseMove"
            @mouseup="handlePagedMouseUp"
            @wheel="handlePagedWheel"
            :style="{
              flex: '1 1 auto',
              minHeight: 0,
              width: '100%',
              display: 'flex',
              flexDirection: 'column',
              background: readingThemeStyle.background,
              color: readingThemeStyle.color,
              fontFamily: readingFontFamily,
              userSelect: 'text',
              cursor: 'pointer'
            }"
          >
            <div
              ref="pagedViewportRef"
              :style="{
                flex: '1 1 auto',
                minHeight: 0,
                width: pagedPageWidth + 'px',
                maxWidth: '100%',
                margin: '0 auto',
                paddingTop: isMobile ? '12px' : '20px',
                paddingBottom: '8px',
                overflow: 'hidden',
                boxSizing: 'border-box'
              }"
            >
              <div
                ref="pagedInnerRef"
                :class="viewerMode === 'markdown' ? 'markdown-preview-content' : ''"
                :style="{
                  position: 'relative',
                  height: '100%',
                  columnWidth: pagedPageWidth + 'px',
                  columnGap: pagedGap + 'px',
                  columnFill: 'auto',
                  fontSize: readerFontSize + 'px',
                  lineHeight: String(readerLineHeight),
                  wordBreak: 'break-word'
                }"
              >
                <div v-if="viewerMode === 'markdown'" v-html="displayMarkdownHtml || renderedHtml"></div>
                <div v-else style="font-family: inherit">
                  <div
                    v-for="item in displayLines"
                    :key="item.line"
                    v-memo="[isLineInItemRange(item, selectedLine), item.text, nerEnabled, knownEntities.length, highlightQuery, isRegexHighlight]"
                    :data-line="item.line"
                    :style="{
                      whiteSpace: 'pre-wrap',
                      marginBottom: '4px',
                      borderRadius: '4px',
                      paddingLeft: item.line === selectedLine ? '10px' : '0px',
                      background: item.line === selectedLine ? 'rgba(24, 160, 88, 0.14)' : 'transparent',
                      borderLeft: item.line === selectedLine ? '3px solid #18a058' : 'none'
                    }"
                  >
                    <template v-if="!item.text || (!(nerEnabled && knownEntities.length > 0) && !highlightQuery)">{{ item.text || '\u00A0' }}</template>
                    <template v-else v-for="(seg, sIdx) in getLineSegments(item.text)" :key="sIdx">
                      <mark
                        v-if="seg.isKeyword"
                        style="background: rgba(250, 173, 20, 0.38); color: inherit; border-radius: 2px; padding: 0 1px"
                      >{{ seg.text }}</mark>
                      <n-popover v-else-if="seg.entity" trigger="hover" placement="top" @update:show="(v) => v && ensureEntityHoverDetails(seg.entity)">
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
                        <div style="font-size: 12px; width: 276px; max-width: 82vw; line-height: 1.5">
                          <div style="display: flex; align-items: center; justify-content: space-between; gap: 6px; margin-bottom: 6px">
                            <div style="display: flex; align-items: center; gap: 6px; min-width: 0">
                              <n-tag size="tiny" :type="seg.entity.meta?.tagType || 'success'" :bordered="false">{{ seg.entity.meta?.label || seg.entity.type || '实体' }}</n-tag>
                              <b style="overflow: hidden; text-overflow: ellipsis; white-space: nowrap">{{ seg.entity.name }}</b>
                            </div>
                            <n-tag size="tiny" :bordered="false" type="default">
                              {{ (entityHoverDetails[seg.entity.name]?.windowHits || seg.entity.frequency || 1) }} 次
                            </n-tag>
                          </div>
                          <div style="opacity: 0.78; font-size: 11.5px; margin-bottom: 6px">
                            {{ seg.entity.description }}
                            <template v-if="entityHoverDetails[seg.entity.name]?.docCount > 0 || entityHoverDetails[seg.entity.name]?.chapterCount > 0">
                              · 关联 {{ entityHoverDetails[seg.entity.name].docCount }} 篇文档 / {{ entityHoverDetails[seg.entity.name].chapterCount }} 章节
                            </template>
                          </div>
                          <div v-if="entityHoverDetails[seg.entity.name]?.loading" style="font-size: 11px; opacity: 0.6; margin-bottom: 8px">正在加载图谱关联…</div>
                          <div v-else-if="entityHoverDetails[seg.entity.name]?.relatedEntities?.length" style="margin-bottom: 8px">
                            <div style="font-size: 11px; opacity: 0.6; margin-bottom: 4px">图谱关联实体（点击定位）：</div>
                            <div style="display: flex; flex-wrap: wrap; gap: 4px">
                              <n-tag
                                v-for="rel in entityHoverDetails[seg.entity.name].relatedEntities"
                                :key="rel.name"
                                size="tiny"
                                :type="rel.tagType"
                                :bordered="false"
                                style="cursor: pointer"
                                @click.stop="searchEntityInDocument(rel.name)"
                              >{{ rel.name }}</n-tag>
                            </div>
                          </div>
                          <div style="display: flex; gap: 6px">
                            <n-button size="tiny" secondary @click="searchEntityInDocument(seg.entity.name)">文内定位</n-button>
                            <n-button size="tiny" type="primary" secondary @click="openEntityInGraph(seg.entity.name)">图谱查看</n-button>
                          </div>
                        </div>
                      </n-popover>
                      <span v-else>{{ seg.text }}</span>
                    </template>
                  </div>
                </div>
              </div>
            </div>
            <div
              @click.stop
              :style="{
                flexShrink: 0,
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'space-between',
                width: pagedPageWidth + 'px',
                maxWidth: '100%',
                margin: '0 auto',
                padding: isMobile ? '6px 10px 10px' : '8px 4px 12px',
                fontSize: '12px',
                opacity: 0.78,
                cursor: 'default'
              }"
            >
              <n-button size="tiny" secondary :disabled="(currentPageIndex <= 0 && (!isStreamingWindow || windowStartLine <= 1)) || loadingMore" @click="turnPage(-1)">
                ‹ 上一页
              </n-button>
              <n-popover v-model:show="pageJumpPopoverShow" trigger="click" placement="top">
                <template #trigger>
                  <span style="cursor: pointer; text-decoration: underline dotted; text-underline-offset: 3px" title="点击跳转指定页">
                    第 {{ currentPageIndex + 1 }} / {{ totalWindowPages }} 页 · {{ readingProgressPercent }}%
                  </span>
                </template>
                <div style="display: flex; flex-direction: column; gap: 6px; padding: 2px">
                  <div style="display: flex; align-items: center; gap: 6px">
                    <span style="font-size: 12px">跳至</span>
                    <n-input-number
                      v-model:value="pageJumpInput"
                      :min="1"
                      :max="totalWindowPages || 1"
                      :show-button="false"
                      size="tiny"
                      style="width: 64px"
                      @keydown.enter="handlePageJumpSubmit"
                    />
                    <span style="font-size: 12px">/ {{ totalWindowPages }} 页</span>
                    <n-button size="tiny" type="primary" secondary @click="handlePageJumpSubmit">前往</n-button>
                  </div>
                  <div style="display: flex; justify-content: space-between; gap: 6px; border-top: 1px solid rgba(128,128,128,0.16); padding-top: 4px">
                    <n-button size="tiny" quaternary @click="jumpToFirstPage">⇤ 首页</n-button>
                    <n-button size="tiny" quaternary @click="jumpToLastPage">尾页 ⇥</n-button>
                  </div>
                </div>
              </n-popover>
              <div style="display: flex; align-items: center; gap: 6px">
                <n-button v-if="isZenMode" size="tiny" secondary @click="zenPillExpanded = !zenPillExpanded" title="沉浸工具栏">
                  ⚙
                </n-button>
                <n-button size="tiny" secondary :disabled="(currentPageIndex >= totalWindowPages - 1 && (!isStreamingWindow || windowEndLine >= totalLines)) || loadingMore" :loading="loadingMore" @click="turnPage(1)">
                  下一页 ›
                </n-button>
              </div>
            </div>
          </div>

          <!-- 代码与纯文本统一基线模式 (基于 NVirtualList 虚拟滚动，支持版心居中、纸张主题、空行压缩与行号隐藏) -->
          <div
            v-else-if="viewerMode === 'code' || viewerMode === 'text'"
            @click="isZenMode && zenPillExpanded && (zenPillExpanded = false)"
            style="flex: 1 1 auto; min-height: 0; width: 100%; overflow: hidden"
            :style="{
              background: readingThemeStyle.background,
              color: readingThemeStyle.color,
              fontFamily: readingFontFamily
            }"
          >
            <div v-if="fileLines.length === 0 && !loading && !errorMessage" style="display: flex; align-items: center; justify-content: center; height: 100%">
              <n-empty description="该文件暂无文本内容（0 字节）" />
            </div>
            <n-virtual-list
              v-else
              ref="virtualListRef"
              style="height: 100%; max-height: 100%"
              :items="displayLines"
              :item-size="28"
              :item-resizable="true"
              key-field="line"
              :on-scroll="handleVirtualScroll"
            >
              <template #default="{ item }">
                <div
                  :id="'line-' + item.line"
                  @click="selectReaderLine(item.line)"
                  :style="[lineRowBaseStyle, readingWidthStyle, {
                    minHeight: (item.text && item.text.trim()) ? '26px' : '10px',
                    height: 'auto',
                    lineHeight: String(readerLineHeight),
                    fontSize: readerFontSize + 'px',
                    background: isLineInItemRange(item, targetLine) && isLinePulsing
                      ? 'rgba(255, 220, 40, 0.35)'
                      : (isLineInItemRange(item, selectedLine) ? 'rgba(24, 160, 88, 0.12)' : 'transparent'),
                    borderLeft: isLineInItemRange(item, selectedLine) ? '3px solid #f0a020' : '3px solid transparent',
                    transition: 'background 0.3s ease'
                  }]"
                >
                  <!-- 行号装订线（支持隐藏） -->
                  <div
                    v-if="showLineNumbers"
                    :style="[lineGutterBaseStyle, {
                      width: '56px',
                      textAlign: 'right',
                      paddingRight: '14px',
                      color: themeVars.textColor3,
                      userSelect: 'none',
                      fontSize: '12px',
                      background: readingThemeStyle.gutterBg,
                      alignSelf: 'stretch'
                    }]"
                  >
                    {{ item.line }}
                  </div>

                  <!-- 行代码/文本内容（支持安全高亮片段与实体标注） -->
                  <div
                    :style="[lineTextStyle, {
                      padding: showLineNumbers ? '2px 14px' : '2px 24px',
                      color: readingThemeStyle.color
                    }]"
                  >
                    <template v-for="(seg, sIdx) in getLineSegments(item.text)" :key="sIdx">
                      <!-- 搜索关键字命中 -->
                      <mark
                        v-if="seg.isKeyword"
                        style="background: rgba(250, 173, 20, 0.38); color: inherit; border-radius: 2px; padding: 0 1px"
                      >{{ seg.text }}</mark>
                      <!-- 实体标注识别 (按人名/地名/机构/术语着色 + 快捷联动卡片) -->
                      <n-popover v-else-if="seg.entity" trigger="hover" placement="top" @update:show="(v) => v && ensureEntityHoverDetails(seg.entity)">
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
                        <div style="font-size: 12px; width: 276px; max-width: 82vw; line-height: 1.5">
                          <div style="display: flex; align-items: center; justify-content: space-between; gap: 6px; margin-bottom: 6px">
                            <div style="display: flex; align-items: center; gap: 6px; min-width: 0">
                              <n-tag size="tiny" :type="seg.entity.meta?.tagType || 'success'" :bordered="false">{{ seg.entity.meta?.label || seg.entity.type || '实体' }}</n-tag>
                              <b style="overflow: hidden; text-overflow: ellipsis; white-space: nowrap">{{ seg.entity.name }}</b>
                            </div>
                            <n-tag size="tiny" :bordered="false" type="default">
                              {{ (entityHoverDetails[seg.entity.name]?.windowHits || seg.entity.frequency || 1) }} 次
                            </n-tag>
                          </div>
                          <div style="opacity: 0.78; font-size: 11.5px; margin-bottom: 6px">
                            {{ seg.entity.description }}
                            <template v-if="entityHoverDetails[seg.entity.name]?.docCount > 0 || entityHoverDetails[seg.entity.name]?.chapterCount > 0">
                              · 关联 {{ entityHoverDetails[seg.entity.name].docCount }} 篇文档 / {{ entityHoverDetails[seg.entity.name].chapterCount }} 章节
                            </template>
                          </div>
                          <div v-if="entityHoverDetails[seg.entity.name]?.loading" style="font-size: 11px; opacity: 0.6; margin-bottom: 8px">正在加载图谱关联…</div>
                          <div v-else-if="entityHoverDetails[seg.entity.name]?.relatedEntities?.length" style="margin-bottom: 8px">
                            <div style="font-size: 11px; opacity: 0.6; margin-bottom: 4px">图谱关联实体（点击定位）：</div>
                            <div style="display: flex; flex-wrap: wrap; gap: 4px">
                              <n-tag
                                v-for="rel in entityHoverDetails[seg.entity.name].relatedEntities"
                                :key="rel.name"
                                size="tiny"
                                :type="rel.tagType"
                                :bordered="false"
                                style="cursor: pointer"
                                @click.stop="searchEntityInDocument(rel.name)"
                              >{{ rel.name }}</n-tag>
                            </div>
                          </div>
                          <div style="display: flex; gap: 6px">
                            <n-button size="tiny" secondary @click="searchEntityInDocument(seg.entity.name)">文内定位</n-button>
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
            @click="handleMarkdownClick"
            @mouseover="handleMarkdownEntityMouseOver"
            @mouseout="handleMarkdownEntityMouseOut"
            :style="{
              flex: '1 1 auto',
              minHeight: 0,
              overflowY: 'auto',
              padding: '24px 36px',
              background: readingThemeStyle.background,
              color: readingThemeStyle.color,
              fontFamily: readingFontFamily,
              lineHeight: String(readerLineHeight)
            }"
          >
            <div v-html="displayMarkdownHtml || renderedHtml" class="markdown-preview-content" :style="readingWidthStyle"></div>
            <div v-if="isStreamingWindow" :style="[readingWidthStyle, { display: 'flex', justifyContent: 'space-between', padding: '16px 0 48px', gap: '12px' }]">
              <n-button size="small" secondary :disabled="windowStartLine <= 1 || loadingMore" :loading="loadingMore && loadMoreDirection === 'prev'" @click="handleLoadMore('prev')">
                ↑ 向上加载 500 行
              </n-button>
              <n-button size="small" type="primary" secondary :disabled="windowEndLine >= totalLines || loadingMore" :loading="loadingMore && loadMoreDirection === 'next'" @click="handleLoadMore('next')">
                ↓ 向下加载 500 行
              </n-button>
            </div>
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

        <!-- 底部极细阅读进度条 -->
        <div
          v-if="totalLines > 0"
          style="height: 3px; width: 100%; background: rgba(128, 128, 128, 0.14); flex-shrink: 0; position: relative"
          :title="'阅读进度: ' + readingProgressPercent + '% (' + targetLine + '/' + totalLines + ' 行)'"
        >
          <div
            :style="{
              height: '100%',
              width: readingProgressPercent + '%',
              background: '#18a058',
              transition: 'width 0.25s ease'
            }"
          ></div>
        </div>
      </n-card>
    </div>

    <!-- 沉浸模式右下角浮动控制微胶囊（默认折叠为极简进度球，点击展开全部工具） -->
    <div
      v-if="isZenMode && (paginationMode !== 'paged' || zenPillExpanded)"
      @mouseenter="zenPillHovered = true"
      @mouseleave="zenPillHovered = false"
      :style="{
        position: 'fixed',
        right: '14px',
        bottom: paginationMode === 'paged' ? '54px' : '16px',
        zIndex: 2010,
        display: 'flex',
        flexWrap: 'wrap',
        alignItems: 'center',
        gap: '6px',
        maxWidth: 'calc(100vw - 28px)',
        background: zenPillExpanded ? 'rgba(28, 28, 34, 0.96)' : 'rgba(24, 24, 28, 0.86)',
        border: zenPillExpanded ? '1px solid rgba(255, 255, 255, 0.14)' : '1px solid transparent',
        padding: zenPillExpanded ? '6px 10px' : '3px 10px',
        borderRadius: zenPillExpanded ? '12px' : '999px',
        boxShadow: '0 6px 20px rgba(0,0,0,0.38)',
        opacity: (zenPillExpanded || zenPillHovered) ? 1 : 0.45,
        transition: 'opacity 0.25s ease, padding 0.2s ease',
        cursor: 'pointer'
      }"
    >
      <!-- 折叠态：极简进度微胶囊 -->
      <div
        v-if="!zenPillExpanded"
        @click.stop="zenPillExpanded = true"
        style="display: flex; align-items: center; gap: 6px; color: #f0f0f0; font-size: 12px; line-height: 22px; user-select: none"
        title="点击展开阅读工具栏"
      >
        <span v-if="totalLines > 0">{{ readingProgressPercent }}%</span>
        <span style="opacity: 0.75">⚙</span>
      </div>

      <!-- 展开态：高对比度紧凑工具栏 -->
      <template v-else>
        <n-popover trigger="click" placement="top-end">
          <template #trigger>
            <n-button size="tiny" secondary round>
              排版
            </n-button>
          </template>
          <div style="width: 260px; display: flex; flex-direction: column; gap: 10px; font-size: 12px; padding: 4px">
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>翻页方式</span>
              <n-radio-group v-model:value="paginationMode" size="tiny">
                <n-radio-button value="scroll" label="滚动" />
                <n-radio-button value="paged" label="翻页" />
              </n-radio-group>
            </div>
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>显示行号</span>
              <n-switch v-model:value="showLineNumbers" size="small" />
            </div>
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>字号 ({{ readerFontSize }}px)</span>
              <n-space :size="4">
                <n-button size="tiny" secondary @click="adjustFontSize(-1)" :disabled="readerFontSize <= 12">A-</n-button>
                <n-button size="tiny" secondary @click="adjustFontSize(1)" :disabled="readerFontSize >= 24">A+</n-button>
              </n-space>
            </div>
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>行距</span>
              <n-radio-group v-model:value="readerLineHeight" size="tiny">
                <n-radio-button :value="1.5" label="1.5" />
                <n-radio-button :value="1.8" label="1.8" />
                <n-radio-button :value="2.1" label="2.1" />
              </n-radio-group>
            </div>
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>版心宽度</span>
              <n-radio-group v-model:value="readingWidth" size="tiny">
                <n-radio-button value="narrow" label="680" />
                <n-radio-button value="medium" label="840" />
                <n-radio-button value="full" label="铺满" />
              </n-radio-group>
            </div>
            <div v-if="viewerMode === 'text'" style="display: flex; justify-content: space-between; align-items: center">
              <span>智能重排</span>
              <n-radio-group v-model:value="reflowMode" size="tiny">
                <n-radio-button value="auto" label="自动" />
                <n-radio-button value="force" label="强制" />
                <n-radio-button value="off" label="关闭" />
              </n-radio-group>
            </div>
            <div style="display: flex; justify-content: space-between; align-items: center">
              <span>字体</span>
              <n-radio-group v-model:value="readingFont" size="tiny">
                <n-radio-button value="auto" label="默认" />
                <n-radio-button value="serif" label="宋体" />
                <n-radio-button value="sans" label="黑体" />
              </n-radio-group>
            </div>
            <div>
              <div style="margin-bottom: 4px">纸张主题</div>
              <n-radio-group v-model:value="readingTheme" size="tiny">
                <n-radio-button value="auto" label="默认" />
                <n-radio-button value="sepia" label="羊皮纸" />
                <n-radio-button value="green" label="护眼绿" />
                <n-radio-button value="night" label="暗夜" />
              </n-radio-group>
            </div>
          </div>
        </n-popover>
        <n-button size="tiny" secondary round @click="mobileDrawerVisible = true">
          目录
        </n-button>
        <n-button size="tiny" secondary round @click="zenHeaderHovered = !zenHeaderHovered">
          {{ zenHeaderHovered ? '隐藏顶栏' : '顶栏' }}
        </n-button>
        <n-button size="tiny" secondary round @click="toggleFindWidget">
          搜索
        </n-button>
        <n-button size="tiny" type="warning" round strong @click="toggleZenMode">
          退出
        </n-button>
        <n-button size="tiny" quaternary circle @click.stop="zenPillExpanded = false" title="收起">
          ×
        </n-button>
      </template>
    </div>

    <!-- Markdown 模式实体悬浮富文本卡片 -->
    <div
      v-if="hoveredEntityCard?.visible && hoveredEntityCard?.entity"
      class="reader-entity-hover-card"
      @mouseenter="cancelEntityHoverClose"
      @mouseleave="scheduleEntityHoverClose"
      :style="{
        position: 'fixed',
        left: hoveredEntityCard.x + 'px',
        top: hoveredEntityCard.y + 'px',
        transform: hoveredEntityCard.placeAbove ? 'translateY(-100%)' : 'none',
        zIndex: 3200,
        width: '296px',
        maxWidth: 'calc(100vw - 24px)',
        padding: '10px 12px',
        borderRadius: '10px',
        background: themeVars.popoverColor || '#1e1e22',
        color: themeVars.textColor1 || '#eee',
        border: '1px solid ' + (themeVars.borderColor || 'rgba(255,255,255,0.12)'),
        boxShadow: '0 8px 28px rgba(0, 0, 0, 0.36)',
        fontSize: '12px',
        lineHeight: '1.5',
        backdropFilter: 'blur(12px)'
      }"
    >
      <div style="display: flex; align-items: center; justify-content: space-between; gap: 6px; margin-bottom: 6px">
        <div style="display: flex; align-items: center; gap: 6px; min-width: 0">
          <n-tag size="tiny" :type="hoveredEntityCard.entity.meta?.tagType || 'success'" :bordered="false">
            {{ hoveredEntityCard.entity.meta?.label || hoveredEntityCard.entity.type || '实体' }}
          </n-tag>
          <b style="font-size: 13px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap">
            {{ hoveredEntityCard.entity.name }}
          </b>
        </div>
        <n-tag size="tiny" :bordered="false" type="default">
          {{ (entityHoverDetails[hoveredEntityCard.entity.name]?.windowHits || hoveredEntityCard.entity.frequency || 1) }} 次
        </n-tag>
      </div>
      <div style="opacity: 0.78; font-size: 11.5px; margin-bottom: 6px">
        {{ hoveredEntityCard.entity.description }}
        <template v-if="entityHoverDetails[hoveredEntityCard.entity.name]?.docCount > 0 || entityHoverDetails[hoveredEntityCard.entity.name]?.chapterCount > 0">
          · 关联 {{ entityHoverDetails[hoveredEntityCard.entity.name].docCount }} 篇文档 / {{ entityHoverDetails[hoveredEntityCard.entity.name].chapterCount }} 章节
        </template>
      </div>
      <div v-if="entityHoverDetails[hoveredEntityCard.entity.name]?.loading" style="font-size: 11px; opacity: 0.6; margin-bottom: 8px">
        正在加载图谱关联…
      </div>
      <div v-else-if="entityHoverDetails[hoveredEntityCard.entity.name]?.relatedEntities?.length" style="margin-bottom: 8px">
        <div style="font-size: 11px; opacity: 0.6; margin-bottom: 4px">图谱关联实体（点击定位）：</div>
        <div style="display: flex; flex-wrap: wrap; gap: 4px">
          <n-tag
            v-for="rel in entityHoverDetails[hoveredEntityCard.entity.name].relatedEntities"
            :key="rel.name"
            size="tiny"
            :type="rel.tagType"
            :bordered="false"
            style="cursor: pointer"
            @click.stop="searchEntityInDocument(rel.name)"
          >{{ rel.name }}</n-tag>
        </div>
      </div>
      <div style="display: flex; gap: 6px; justify-content: flex-end; flex-wrap: wrap;">
        <n-button size="tiny" type="error" secondary @click="blockHoveredEntityAsStopword(hoveredEntityCard.entity.name)">屏蔽此词</n-button>
        <n-button size="tiny" quaternary @click="openNerCuration">治理规则</n-button>
        <n-button size="tiny" secondary @click="searchEntityInDocument(hoveredEntityCard.entity.name)">文内定位</n-button>
        <n-button size="tiny" type="primary" secondary @click="openEntityInGraph(hoveredEntityCard.entity.name)">图谱查看</n-button>
      </div>
    </div>
  </div>
`;

export default component;
