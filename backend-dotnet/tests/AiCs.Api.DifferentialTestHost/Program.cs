using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiCs.Api.Controllers;
using AiCs.Api.DifferentialTestHost;
using AiCs.Api.Serialization;
using AiCs.Application.Health;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;

if (args is ["--chat" or "--knowledge-bases"])
{
    Environment.ExitCode = await RunReplayAsync(args[0] == "--knowledge-bases");
    return;
}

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

static async Task<int> RunReplayAsync(bool knowledgeBases)
{
    var label = knowledgeBases ? "Knowledge base" : "Chat";
    var suite = knowledgeBases ? "auth,knowledge-bases" : "auth,users,profile,conversations,messages";
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    Console.CancelKeyPress += Cancel;
    void Cancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        timeout.Cancel();
    }

    var stage = "database startup";
    try
    {
        var ct = timeout.Token;
        await using var database = new PostgreSqlBuilder("postgres:17.4")
            .WithDatabase(knowledgeBases ? "aics_kb_diff" : "aics_chat_diff")
            .WithPassword(Secret())
            .WithLogger(NullLogger.Instance)
            .Build();
        await database.StartAsync(ct);

        stage = "API startup";
        const string username = "identity-fixture-admin";
        var password = Secret();
        var key = Secret();
        var apiInfo = Child("dotnet", Path.Combine(AppContext.BaseDirectory, "AiCs.Api.dll"),
            "--urls", "http://127.0.0.1:0");
        apiInfo.WorkingDirectory = AppContext.BaseDirectory;
        apiInfo.Environment["ConnectionStrings__Postgres"] = database.GetConnectionString();
        apiInfo.Environment["ADMIN_USERNAME"] = username;
        apiInfo.Environment["ADMIN_PASSWORD"] = password;
        apiInfo.Environment["ENCRYPTION_KEY"] = key;
        using var api = Process.Start(apiInfo) ?? throw new InvalidOperationException();
        try
        {
            _ = api.StandardError.BaseStream.CopyToAsync(Stream.Null);
            using var startup = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startup.CancelAfter(TimeSpan.FromSeconds(45));
            var origin = await ReadOriginAsync(api, startup.Token);
            _ = api.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
            using var login = await http.PostAsJsonAsync(origin + "/login", new { username, password }, startup.Token);
            login.EnsureSuccessStatusCode();

            stage = "replay";
            var runner = Child("pwsh", "-NoProfile", "-NonInteractive", "-File",
                Path.GetFullPath(Path.Combine("porting", "Invoke-IdentityDiff.ps1")),
                "-Mode", "Verify", "-BaseUri", origin, "-Suite", suite);
            runner.Environment["ADMIN_PASSWORD"] = password;
            runner.Environment["ENCRYPTION_KEY"] = key;
            runner.Environment["IDENTITY_DIFF_DISPOSABLE"] = "1";
            foreach (var name in new[] { "AGENT", "NEW", "WRONG", "RESET1", "RESET2" })
            {
                runner.Environment[$"IDENTITY_DIFF_{name}_PASSWORD"] = Secret();
            }

            using var replay = Process.Start(runner) ?? throw new InvalidOperationException();
            try
            {
                var stdout = replay.StandardOutput.ReadToEndAsync(ct);
                var stderr = replay.StandardError.ReadToEndAsync(ct);
                await replay.WaitForExitAsync(ct);
                var diagnostics = await stderr;
                if (knowledgeBases)
                {
                    Console.Write(await stdout);
                    Console.Error.Write(diagnostics);
                    return replay.ExitCode;
                }
                var report = (await stdout).Trim();
                if (replay.ExitCode != 0 || !Regex.IsMatch(report,
                    @"\AVerify: [1-9][0-9]{0,5} scenarios, [1-9][0-9]{0,5} method/path combinations, zero differences\.\z"))
                {
                    Console.Error.WriteLine($"Chat replay failed (exit {replay.ExitCode}; diagnostics redacted).");
                    return 1;
                }

                Console.WriteLine(report);
                return 0;
            }
            finally
            {
                await StopAsync(replay);
            }
        }
        finally
        {
            await StopAsync(api);
        }
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine($"{label} differential cancelled or timed out.");
        return 1;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"{label} {stage} failed ({error.GetType().Name}; diagnostics redacted).");
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= Cancel;
    }
}

static string Secret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

static ProcessStartInfo Child(string file, params string[] args)
{
    var info = new ProcessStartInfo(file)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    // Never inherit application settings that could redirect the fixture to a shared database or listener.
    info.Environment.Clear();
    foreach (var name in new[] { "PATH", "PATHEXT", "SystemRoot", "TEMP", "TMP", "HOME", "USERPROFILE",
                 "LOCALAPPDATA", "APPDATA", "DOTNET_ROOT", "TZ", "LANG" })
    {
        if (Environment.GetEnvironmentVariable(name) is { } value) info.Environment[name] = value;
    }
    foreach (var arg in args) info.ArgumentList.Add(arg);
    return info;
}

static async Task<string> ReadOriginAsync(Process api, CancellationToken ct)
{
    while (await api.StandardOutput.ReadLineAsync(ct) is { } line)
    {
        var match = Regex.Match(line, @"Now listening on: (http://127\.0\.0\.1:[0-9]+)$");
        if (match.Success) return match.Groups[1].Value;
    }

    throw new InvalidOperationException("API exited before binding its loopback port.");
}

static async Task StopAsync(Process process)
{
    if (!process.HasExited)
    {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
    }
}
