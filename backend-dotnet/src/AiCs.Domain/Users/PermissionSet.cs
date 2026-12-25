using Compendium.Core.Results;

namespace AiCs.Domain.Users;

public sealed class PermissionSet
{
    private static readonly string[] AllowedPermissionKeys =
    [
        "chat",
        "kb_test",
        "knowledge",
        "faqs",
        "analytics",
        "logs",
        "prompts",
        "settings",
        "users"
    ];

    private static readonly string[] AdministratorPermissionKeys =
        AllowedPermissionKeys.Order(StringComparer.Ordinal).ToArray();

    private static readonly PermissionSet DefaultAgentPermissionSet =
        new(["chat"]);

    private readonly string[] _values;

    private PermissionSet(IEnumerable<string> values) =>
        _values = values.ToArray();

    public IReadOnlyList<string> Values => _values;

    public static Result<PermissionSet> Create(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return Result.Failure<PermissionSet>(InvalidPermissions());
        }

        var normalized = values
            .Where(value => value is not null)
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        var allowed = new HashSet<string>(AllowedPermissionKeys, StringComparer.Ordinal);
        if (normalized.Any(value => !allowed.Contains(value)))
        {
            return Result.Failure<PermissionSet>(InvalidPermissions());
        }

        return Result.Success(new PermissionSet(normalized));
    }

    public static Result<PermissionSet> ForRole(string role, IEnumerable<string>? values)
    {
        if (string.Equals(role, "admin", StringComparison.Ordinal))
        {
            if (values is not null)
            {
                var validation = Create(values);
                if (validation.IsFailure)
                {
                    return Result.Failure<PermissionSet>(validation.Error);
                }
            }

            return Result.Success(new PermissionSet(AdministratorPermissionKeys));
        }

        if (!string.Equals(role, "agent", StringComparison.Ordinal))
        {
            return Result.Failure<PermissionSet>(Error.Validation(
                "user.role.invalid",
                "Role must be admin or agent."));
        }

        if (values is null)
        {
            return Result.Success(DefaultAgentPermissionSet);
        }

        var materialized = values.ToArray();
        if (materialized.Length == 0)
        {
            return Result.Success(DefaultAgentPermissionSet);
        }

        return Create(materialized);
    }

    public static PermissionSet ForLegacyAgent(IEnumerable<string>? values)
    {
        if (values is null)
        {
            return DefaultAgentPermissionSet;
        }

        var result = Create(values);
        return result.IsSuccess && result.Value.Values.Count > 0
            ? result.Value
            : DefaultAgentPermissionSet;
    }

    private static Error InvalidPermissions() =>
        Error.Validation("user.permissions.invalid", "One or more permission keys are invalid.");
}
