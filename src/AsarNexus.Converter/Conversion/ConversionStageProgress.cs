namespace AsarNexus.Converter.Conversion;

// Set by orchestration boundaries, never inferred from a module's inner phase.
internal enum ConversionStage
{
    Source = 1, Dependencies, Forge, Inputs, Assets, Shaders, Modules, Audio, Runtime, Publication
}

internal sealed class ConversionStageProgress(string job, Action<ConversionProgress> callback, bool uiOnly = false)
{
    public const int Count = 10;
    private readonly Lock gate = new();
    private ConversionStage current = ConversionStage.Source;
    private int step, steps = 1;
    private ConversionProgress last = new(job, "index", 0, 0);
    private bool complete;

    public void UseFullConversion()
    {
        lock (gate) uiOnly = false;
    }

    public void Begin(ConversionStage stage, string phase, int steps = 1)
    {
        lock (gate)
        {
            current = stage; this.steps = steps; complete = false; Step(0, phase);
        }
    }

    public void Step(int step, string phase)
    {
        lock (gate)
        {
            this.step = step;
            Publish(new(job, phase, 0, 0), ProgressSteps.Within(new(phase), step, steps));
        }
    }

    public void Complete()
    {
        lock (gate)
        {
            complete = true;
            last = last with { StageCompleted = 1, StageTotal = 1, StageIndeterminate = false };
            callback(last);
        }
    }

    public void Report(ConversionProgress value)
    {
        lock (gate)
        {
            var work = value is { OverallCompleted: >= 0, OverallTotal: > 0 }
                ? new OperationProgress(value.Phase, value.OverallCompleted.Value, value.OverallTotal.Value)
                : new OperationProgress(value.Phase, value.Completed, value.Total);
            if (current == ConversionStage.Dependencies && step == 1)
                work = ProgressSteps.Within(work, value.Phase == "Checking indexed files" ? 0 : 1, 2);
            if (current == ConversionStage.Inputs && step == 0)
                work = ProgressSteps.Within(work, value.Phase switch { "Verifying source tables" => 0, "Verifying saved input packs" => 1, _ => 2 }, 3);
            if (current == ConversionStage.Shaders)
            {
                if (value.Phase == "Resolving source shader programs") work = work with { Total = 0 };
                work = ProgressSteps.Within(work, value.Phase switch { "Reading native shader controls" => 0, "Assembling shared shader banks" => 2, _ => 1 }, 3);
            }
            if (current == ConversionStage.Audio)
                work = ProgressSteps.Within(work, value.Phase switch { "Checking installed audio tables" => 0, "Preparing campaign audio" => 2, _ => 1 }, 3);
            var measured = complete ? new OperationProgress(value.Phase, 1, 1) : ProgressSteps.Within(work, step, steps);
            Publish(value, measured);
        }
    }

    private void Publish(ConversionProgress value, OperationProgress measured)
    {
        lock (gate)
        {
            var stage = uiOnly ? current switch { ConversionStage.Runtime => 4, ConversionStage.Publication => 5, _ => (int)current } : (int)current;
            last = value with
            {
                Stage = stage,
                Stages = uiOnly ? 5 : Count,
                StageCompleted = measured.Completed,
                StageTotal = measured.Total,
                StageIndeterminate = measured.IsIndeterminate
            };
            callback(last);
        }
    }
}
