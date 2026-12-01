export function normalizeChunkingSpec(raw) {
    if (!raw) return null;
    const id = raw.id ?? raw.Id ?? '';
    const mode = raw.mode ?? raw.Mode ?? 'Adaptive';
    const strategyType = raw.strategyType ?? raw.StrategyType ?? 'Balanced';
    const adaptiveLevel = raw.adaptiveLevel ?? raw.AdaptiveLevel ?? 'Level2';
    const maxTokens = Number(raw.maxTokens ?? raw.MaxTokens ?? 512);
    const minTokens = Number(raw.minTokens ?? raw.MinTokens ?? 50);
    const overlapTokens = Number(raw.overlapTokens ?? raw.OverlapTokens ?? 50);
    const targetWindowUtilizationPercent = Number(raw.targetWindowUtilizationPercent ?? raw.TargetWindowUtilizationPercent ?? 70);
    const preserveCodeBlocks = raw.preserveCodeBlocks ?? raw.PreserveCodeBlocks ?? true;
    const preserveTables = raw.preserveTables ?? raw.PreserveTables ?? true;
    const preserveHeadings = raw.preserveHeadings ?? raw.PreserveHeadings ?? true;
    const isBuiltin = Boolean(raw.isBuiltin ?? raw.IsBuiltin ?? false);
    const isLegacySnapshot = Boolean(raw.isLegacySnapshot ?? raw.IsLegacySnapshot ?? false);
    const referencedKbCount = Number(raw.referencedKbCount ?? raw.ReferencedKbCount ?? 0);
    const displayName = (raw.displayName ?? raw.DisplayName ?? '').trim()
        || `${strategyType} (${mode})`;
    const description = (raw.description ?? raw.Description ?? '').trim()
        || `Max ${maxTokens} / Min ${minTokens} / 重叠 ${overlapTokens} tokens`;

    return {
        id,
        displayName,
        description,
        mode,
        strategyType,
        adaptiveLevel,
        maxTokens,
        minTokens,
        overlapTokens,
        targetWindowUtilizationPercent,
        preserveCodeBlocks,
        preserveTables,
        preserveHeadings,
        isBuiltin,
        isLegacySnapshot,
        referencedKbCount
    };
}

export function formatChunkingSpecOptionLabel(raw) {
    const spec = normalizeChunkingSpec(raw);
    if (!spec) return '';
    return `${spec.displayName} · ${spec.maxTokens} tokens / 重叠 ${spec.overlapTokens} / ${spec.adaptiveLevel}`;
}

export function formatChunkingSpecSummary(raw) {
    const spec = normalizeChunkingSpec(raw);
    if (!spec) return '未解析规格参数';
    const guards = [
        spec.preserveCodeBlocks ? '代码' : null,
        spec.preserveTables ? '表格' : null,
        spec.preserveHeadings ? '标题' : null
    ].filter(Boolean).join('/');
    return `Max ${spec.maxTokens} · Min ${spec.minTokens} · 重叠 ${spec.overlapTokens} · 窗口 ${spec.targetWindowUtilizationPercent}% · ${spec.mode}/${spec.adaptiveLevel}${guards ? ` · 保护[${guards}]` : ''}`;
}

export function findChunkingSpec(specs, specId) {
    if (!Array.isArray(specs) || !specId) return null;
    const target = String(specId).toLowerCase();
    const match = specs.find(s => String(s?.id ?? s?.Id ?? '').toLowerCase() === target);
    return normalizeChunkingSpec(match);
}
