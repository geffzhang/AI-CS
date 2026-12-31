namespace AiCs.Domain.AiConfigurations;

public sealed record AiConfigurationPayload(
    string Provider,
    string ApiUrl,
    string ApiKey,
    string Model,
    string ModelType,
    bool IsActive,
    bool IsPublic,
    string Description);
