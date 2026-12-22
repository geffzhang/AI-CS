using AiCs.Infrastructure;
using AiCs.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:Postgres must be configured before the API can start.");
}

builder.Services.AddAiCsInfrastructure(connectionString);
builder.Services.AddControllers();
var app = builder.Build();
await app.Services.GetRequiredService<DatabaseInitializer>().InitializeAsync();
app.MapControllers();
app.Run();

public partial class Program
{
}
