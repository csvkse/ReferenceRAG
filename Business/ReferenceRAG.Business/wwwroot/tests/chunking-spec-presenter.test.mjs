import test from 'node:test';
import assert from 'node:assert/strict';
import {
    normalizeChunkingSpec,
    formatChunkingSpecOptionLabel,
    formatChunkingSpecSummary,
    findChunkingSpec
} from '../shared/chunking-spec.js';

test('chunking-spec presenter formats distinct labels for built-in CodeFirst variants and legacy snapshots', () => {
    const codeOverlap = normalizeChunkingSpec({
        Id: 'spec_chunk_code_first',
        DisplayName: '代码优先·含重叠 (CodeFirst)',
        Mode: 'Adaptive',
        StrategyType: 'CodeFirst',
        AdaptiveLevel: 'Level2',
        MaxTokens: 1024,
        MinTokens: 60,
        OverlapTokens: 80,
        TargetWindowUtilizationPercent: 75,
        IsBuiltin: true
    });
    const codeNoOverlap = normalizeChunkingSpec({
        Id: 'spec_chunk_lexical_code',
        DisplayName: '代码优先·无重叠 (CodeFirst)',
        Mode: 'Adaptive',
        StrategyType: 'CodeFirst',
        AdaptiveLevel: 'Level2',
        MaxTokens: 1200,
        MinTokens: 100,
        OverlapTokens: 0,
        TargetWindowUtilizationPercent: 85,
        IsBuiltin: true
    });

    assert.notEqual(
        formatChunkingSpecOptionLabel(codeOverlap),
        formatChunkingSpecOptionLabel(codeNoOverlap)
    );
    assert.match(formatChunkingSpecSummary(codeNoOverlap), /Max 1200/);
    assert.match(formatChunkingSpecSummary(codeNoOverlap), /重叠 0/);
    assert.equal(findChunkingSpec([codeOverlap, codeNoOverlap], 'SPEC_CHUNK_LEXICAL_CODE')?.id, 'spec_chunk_lexical_code');
});
