using System;
using System.Diagnostics;
using ReferenceRAG.Core.Features.Ocr.Domain;

namespace ReferenceRAG.Core.Features.Ocr.StateMachine;

/// <summary>
/// 单次 OCR 推理执行流水线状态机 (Tier 2 Execution FSM)
/// 精确记录各子阶段状态跃迁与毫秒耗时遥测。
/// </summary>
public sealed class OcrExecutionStateMachine
{
    private readonly Stopwatch _totalSw = Stopwatch.StartNew();
    private readonly Stopwatch _phaseSw = Stopwatch.StartNew();

    private double _decodeMs;
    private double _preprocessMs;
    private double _queueWaitMs;
    private double _inferenceMs;
    private double _postprocessMs;

    public OcrExecutionPhase CurrentPhase { get; private set; } = OcrExecutionPhase.ValidatingInput;

    public void TransitionTo(OcrExecutionPhase nextPhase)
    {
        var elapsedMs = _phaseSw.Elapsed.TotalMilliseconds;
        switch (CurrentPhase)
        {
            case OcrExecutionPhase.ValidatingInput:
                _decodeMs += elapsedMs;
                break;
            case OcrExecutionPhase.Preprocessing:
                _preprocessMs += elapsedMs;
                break;
            case OcrExecutionPhase.AcquiringLane:
                _queueWaitMs += elapsedMs;
                break;
            case OcrExecutionPhase.InferringPrimary:
            case OcrExecutionPhase.EscalatingCascade:
                _inferenceMs += elapsedMs;
                break;
            case OcrExecutionPhase.PostProcessing:
                _postprocessMs += elapsedMs;
                break;
        }

        CurrentPhase = nextPhase;
        _phaseSw.Restart();
    }

    public OcrTimingsMs BuildTimings()
    {
        _totalSw.Stop();
        return new OcrTimingsMs(
            Decode: Math.Round(_decodeMs, 2),
            Preprocess: Math.Round(_preprocessMs, 2),
            QueueWait: Math.Round(_queueWaitMs, 2),
            Inference: Math.Round(_inferenceMs, 2),
            Postprocess: Math.Round(_postprocessMs, 2),
            Total: Math.Round(_totalSw.Elapsed.TotalMilliseconds, 2));
    }
}
