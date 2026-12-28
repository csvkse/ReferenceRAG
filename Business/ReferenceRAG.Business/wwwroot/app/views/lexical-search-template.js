// Search.js contains a generated template literal; keep this small extension separate.
export function enableLexicalSearchTemplate(template) {
    return template
        .replace('<n-radio-button value="Quick" label="快速" />',
            '<n-radio-button value="Quick" label="快速" />\n            <n-radio-button value="Lexical" label="词法" />')
        .replace('<!-- Advanced collapse -->', '<n-select v-model:value="selectedKbIds" :options="kbOptions" multiple clearable placeholder="选择知识库（默认检索全部知识库）" />\n        <!-- Advanced collapse -->')
        .replace('<!-- Advanced collapse -->', `
            <n-space v-if="selectedKbIds.length === 1" vertical>
              <n-space align="center">
                <n-input v-model:value="documentName" placeholder="输入书名或文件名" @keydown.enter.prevent="findDocuments" />
                <n-select v-model:value="documentNameMatch" :options="documentNameModes" style="min-width: 105px" aria-label="文件名匹配方式" />
                <n-button :disabled="!documentName.trim()" :loading="documentsLoading" @click="findDocuments">查找文件</n-button>
              </n-space>
              <n-select v-if="documentOptions.length" v-model:value="selectedDocumentIds" :options="documentOptions" :max="32" multiple clearable placeholder="选择限定检索的文件（可多选）" />
              <n-alert v-if="documentLookupError" type="error">{{ documentLookupError }}</n-alert>
              <n-text v-else-if="documentLookupStatus" depth="3" role="status">{{ documentLookupStatus }}</n-text>
            </n-space>
            <!-- Advanced collapse -->`)
        .replace('v-if="chunk.filePath" text size="small" type="primary" @click="handleJumpToReader(chunk)"',
            'v-if="chunk.filePath && !(chunk.citationRef && chunk.filePath.toLowerCase().endsWith(\'.pdf\'))" text size="small" type="primary" @click="handleJumpToReader(chunk)"')
        .replace(/(<n-button text size="small" @click="handleDrilldown\(chunk\)">[\s\S]*?)深入查询/,
            (_, start) => `${start.replace('<n-button ', '<n-button v-if="!searchResponse.knowledgeBase || chunk.citationRef" ')}{{ chunk.citationRef ? '回读证据' : '深入查询' }}`)
        .replace('<n-card title="扩展上下文" size="small">',
            '<n-alert v-if="drilldownResponse.error" type="error">{{ drilldownResponse.error }}</n-alert>\n          <n-card v-else :title="drilldownResponse.evidenceLabel || \'扩展上下文\'" size="small">')
        .replace('v-else-if="searched && !loading && !searchError"', 'v-else-if="searched && !loading && !searchResponse?.chunks?.length"')
        // 宽松兜底提示：地板层结果与精确命中在界面上完全一样，必须显式区分，
        // 否则用户会把"回落虚词"的结果当成真的匹配到了自己的查询。
        .replace('<n-tag size="small">耗时 {{ searchResponse.stats.durationMs }}ms</n-tag>',
            '<n-tag v-if="searchResponse.noMatch" type="error" size="small" round :title="searchResponse.noMatchReason || \'返回内容与查询无关\'">⚠ 未命中查询</n-tag>\n          <n-tag v-if="searchResponse.usedRecallFloor" type="warning" size="small" round title="查询的内容词在本知识库中不存在，以下为回落高频虚词的宽松结果">⚠ 宽松兜底</n-tag>\n          <n-tag v-if="recallChannelLabel(searchResponse.kbChannels)" size="small" :bordered="false" round>通道 {{ recallChannelLabel(searchResponse.kbChannels) }}</n-tag>\n          <n-tag size="small">耗时 {{ searchResponse.stats.durationMs }}ms</n-tag>')
        // 逐条覆盖率标签：覆盖率 = 命中锚点数 / 锚点总数。< 20% 基本等于"只是碰巧共享了虚词"。
        .replace('<n-tag :type="getScoreType(chunk.score)" size="small" title="融合分数">',
            '<n-tag v-if="chunk.coverage != null && chunk.coverage < 0.2" type="warning" size="small" :bordered="false" round :title="`查询词覆盖率 ${Math.round(chunk.coverage * 100)}%`">宽松匹配 {{ Math.round(chunk.coverage * 100) }}%</n-tag>\n                <n-tag :type="getScoreType(chunk.score)" size="small" title="融合分数">')
        .replace('<n-tag :type="getScoreType(chunk.score)" size="small" title="融合分数">',
            '<n-tag v-if="searchResponse?.stats?.isDegraded" type="warning" size="small" title="容灾降级">词法降级</n-tag>\n            <n-tag v-if="searchResponse.mode !== \'Lexical\' && searchResponse.mode !== 5" :type="getScoreType(chunk.score)" size="small" title="融合分数">');
}

export function knowledgeBaseRequest(query, ids, topK, mode, folders = [], documentIds = []) {
    const isLexical = (mode || '').toLowerCase() === 'lexical';
    const payload = {
        query,
        topK,
        mode: isLexical ? 'lexical' : 'auto',
        allowDegrade: !isLexical
    };
    if (ids && ids.length > 0) {
        payload.knowledgeBaseIds = [...ids];
    }
    if (folders && folders.length > 0) {
        payload.folders = folders;
    }
    if (documentIds.length > 0) {
        payload.documentIds = [...documentIds];
    }
    return payload;
}

export function knowledgeBaseIndexSummary(data, ids) {
    if (!data) return null;
    const scoped = (data.accessibleKnowledgeBases ?? []).filter(kb =>
        kb.enabled && (ids.length === 0 || ids.includes(kb.id)));
    const available = scoped.filter(kb => kb.status === 'available');
    const hybrid = available.filter(kb => !kb.isPureLexical);
    return {
        binding: [...new Set(scoped.filter(kb => !kb.isPureLexical && kb.embeddingSpecId)
            .map(kb => kb.embeddingSpecId))].join(' / '),
        embeddingEnabled: data.embeddingEnabled,
        rerankEnabled: data.rerankEnabled,
        incomplete: available.length !== scoped.length || ids.some(id => !scoped.some(kb => kb.id === id)),
        countsAvailable: available.length > 0 || (scoped.length === 0 && ids.length === 0),
        files: available.reduce((sum, kb) => sum + kb.documentCount, 0),
        lexicalReady: available.filter(kb => kb.lexicalStatus === 'Ready' && kb.chunkCount > 0).length,
        lexicalPending: available.some(kb => kb.chunkCount > 0 && kb.lexicalStatus !== 'Ready'),
        vectorized: hybrid.reduce((sum, kb) => sum + kb.vectorizedChunkCount, 0),
        vectorTarget: hybrid.reduce((sum, kb) => sum + kb.chunkCount, 0)
    };
}

export function recallChannelLabel(channels) {
    const values = Object.values(channels ?? {});
    const lexical = values.includes('lexical') || values.includes('hybrid');
    const vector = values.includes('vector') || values.includes('hybrid');
    return lexical && vector ? '向量+词法' : vector ? '向量' : lexical ? '词法' : '';
}

export function knowledgeBaseResponse(data, mode) {
    const durationMs = data.elapsedMs || (data.elapsed ? (() => {
        const elapsed = /^(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)$/.exec(data.elapsed || '');
        return elapsed ? ((+(elapsed[1] || 0) * 24 + +elapsed[2]) * 3600 + +elapsed[3] * 60 + +elapsed[4]) * 1000 : 0;
    })() : 0);
    const isEarlyPruned = !!(data.earlyPruned || (mode !== 'Lexical' && (data.items || []).length > 0 && (data.items || []).every(i => i.scoreKind === 'BM25' || i.scoreKind === 2)));
    const hits = data.hits || [];
    const items = data.items || [];
    const chunks = hits.length > 0
        ? hits.map(hit => ({
            refId: hit.chunkId || hit.citationRef?.chunkId,
            fileId: hit.documentId || hit.citationRef?.documentId,
            filePath: hit.sourceKey,
            title: hit.title || hit.sourceKey,
            content: hit.excerpt,
            score: hit.score,
            scoreTrace: hit.scoreTrace,
            scoreKind: hit.scoreKind,
            source: hit.connectorName || hit.connectorId || hit.source || '',
            citationRef: hit.citationRef,
            startLine: hit.startLine,
            endLine: hit.endLine,
            headingPath: hit.headingPath,
            coverage: hit.coverage ?? null,
            isFloor: !!hit.isFloor,
            channels: hit.channels || null
        }))
        : items.map(item => ({
            refId: item.chunkId,
            fileId: item.documentId,
            filePath: item.sourceKey,
            title: item.sourceKey,
            content: item.text,
            score: item.score,
            scoreKind: item.scoreKind,
            source: item.connectorId,
            locator: item.locator,
            startLine: item.startLine,
            endLine: item.endLine,
            headingPath: item.headingPath,
            coverage: item.coverage ?? null,
            isFloor: !!item.isFloor,
            channels: item.channels || null
        }));

    return {
        knowledgeBase: true,
        mode,
        outcome: data.outcome || (chunks.length > 0 ? 'matched' : 'no_match'),
        completeness: data.completeness || 'complete',
        usedRecallFloor: !!data.usedRecallFloor,
        noMatch: !!data.noMatch,
        noMatchReason: data.noMatchReason || null,
        kbChannels: data.kbChannels || null,
        chunks,
        files: [],
        context: '',
        stats: {
            durationMs: Math.round(durationMs),
            estimatedTokens: 0,
            isDegraded: !!(data.degraded || data.indexDegraded),
            degradeReason: data.degradationReason || null,
            isEarlyPruned,
            timingChain: data.timingChain || null
        }
    };
}
