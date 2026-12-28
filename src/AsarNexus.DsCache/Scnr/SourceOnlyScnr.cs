namespace AsarNexus.DsCache.Scnr;

/// <summary>In-memory source-only entry point. No carrier or target cache is read.</summary>
public static class SourceOnlyScnr
{
    public sealed record Result(byte[] Payload, SingletonTransformReceipt ConversionReceipt);

    public static Result ConvertSingleton(byte[] originalPayload, string sourceIdentity)
    {
        var layout = UcshHeadLayout.Parse(originalPayload, sourceIdentity);
        var transformed = SingletonLightingTransformer.Transform(layout);
        return new Result(transformed.Payload, transformed.Receipt);
    }
}
