using System.Text.Json;
using AiCs.Api.Controllers;
using AiCs.Api.DifferentialTestHost;
using AiCs.Api.Serialization;
using AiCs.Application.Health;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:18082");
builder.Services.AddSingleton<IRetrievalHealth, DeterministicRetrievalHealth>();
builder.Services.AddControllers(options =>
    {
        options.Conventions.Add(new RetrievalHealthControllerConvention(builder.Services));
    })
    .AddApplicationPart(typeof(HealthController).Assembly)
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.Converters.Add(new GoTimestampJsonConverter());
    });

var app = builder.Build();
app.MapControllers();
await app.RunAsync();
