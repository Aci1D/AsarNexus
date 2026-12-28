using AsarNexus.Converter.Generation.Planning;
using AsarNexus.Converter.Generation.Preparation;

namespace AsarNexus.Converter.Generation.Runtime;

// Menu conversion needs source identity and native layouts, not converted
// campaign payloads. Keep this independent of the full effective asset graph.
public sealed record MenuBuildContext(string SourcePlanId, string InputFingerprint, string NativeManifestId, string SchemaId)
{
    internal static MenuBuildContext Read(MenuSourceRequest request, CatalogSnapshot catalog)
    {
        var context = request.Context;
        if (context is null)
        {
            var effective = InputFiles.Read(request.Inputs.CacheRoot,
                InputFiles.PathFor("effective-plans", request.EffectivePlanId), 128L * 1024 * 1024,
                ConverterJsonContext.Default.EffectivePlan, request.EffectivePlanId);
            context = new(effective.SourcePlanId, effective.InputFingerprint, effective.NativeManifestId, effective.SchemaId);
        }
        if (context.SourcePlanId != request.Inputs.PlanId || context.InputFingerprint != catalog.Fingerprint)
            throw InputFiles.Damaged();
        return context;
    }
}
