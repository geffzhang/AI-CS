namespace AiCs.Api.Configuration;

public sealed record BootstrapAdminOptions(string Username, string? Password)
{
    public static BootstrapAdminOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var username = configuration["ADMIN_USERNAME"];
        return new BootstrapAdminOptions(
            string.IsNullOrWhiteSpace(username) ? "admin" : username,
            configuration["ADMIN_PASSWORD"]);
    }
}
