using AsarNexus.Converter.Generation.Preparation;

namespace AsarNexus.Converter.Generation.Conversion;

public sealed record ConversionAuditRequest(InputRequest Inputs, string EffectivePlanId);
