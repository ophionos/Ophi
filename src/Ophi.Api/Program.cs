using FluentValidation;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Ophi.Api.Common;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.HealthChecks;
using Ophi.Api.Common.Middleware;
using Ophi.Api.Common.Startup;
using Ophi.Domain.Entities;
using Ophi.Infrastructure;
using Ophi.Infrastructure.Metrics;
using Ophi.Infrastructure.Persistence;
using Ophi.Infrastructure.Settings;
using Ophi.Worker.Configuration;
using Ophi.Worker.Services;
using Ophi.Worker.Settings;
using Prometheus;
using Scalar.AspNetCore;
using Wolverine;
using Wolverine.FluentValidation;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = RequestLimits.DefaultBodyBytes);

builder.Services.AddInfrastructure(builder.Configuration);

var enableWorker = builder.Configuration.GetValue<bool>("ENABLE_WORKER");
builder.Host.UseWolverine(opts =>
{
    // Shared Wolverine config (queues, retries, Postgres persistence/transport, routing) lives in
    // WolverineConfig so the API and Worker can't drift. Embedded = in-process worker (single container); otherwise
    // the API only routes ScrapeProductUrlCommand out to the worker over the Postgres transport.
    var postgresConnectionString = builder.Configuration.GetConnectionString("Postgres")
        ?? builder.Configuration["POSTGRES_CONNECTION"];
    WolverineConfig.Configure(
        opts,
        enableWorker ? WolverineMode.Embedded : WolverineMode.SplitApi,
        postgresConnectionString);

    opts.UseFluentValidation();
});

builder.Services.AddValidatorsFromAssembly(typeof(Program).Assembly);
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();

// In-memory SSE connection registry — tracks the live EventSource streams this API instance hosts,
// fanned out to by PushLiveUpdateHandler when a LiveUpdate arrives (in-process or over the transport).
builder.Services.AddSingleton<Ophi.Api.Common.Events.ISseConnectionRegistry, Ophi.Api.Common.Events.SseConnectionRegistry>();

// TimeProvider — single abstraction for "what time is it" so tests can fake it.
// Production uses TimeProvider.System; tests substitute FakeTimeProvider in their
// WebApplicationFactory override.
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddOpenApi(options =>
{
    // Every slice nests a Request and a Response, which would otherwise share one schema each.
    options.CreateSchemaReferenceId = type =>
    {
        var id = OpenApiOptions.CreateDefaultSchemaReferenceId(type);
        return id is null || type.Type.DeclaringType is not { } slice ? id : slice.Name + id;
    };
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Info.Title = "Ophi API";
        document.Info.Version = "v1";
        document.Info.Description = "Price tracking and comparison API. Cookie-based authentication required for all endpoints except /auth/*.";
        return Task.CompletedTask;
    });
});

builder.Services.Configure<AlertSettings>(
    builder.Configuration.GetSection(AlertSettings.SectionName));
// At start: a value such as "no" would otherwise fail each registration with a 500.
builder.Services.AddOptions<RegistrationSettings>()
    .Bind(builder.Configuration.GetSection(RegistrationSettings.SectionName))
    .ValidateOnStart();

// Conditionally enable embedded Worker (single-container deployments)
if (enableWorker)
{
    builder.Services.Configure<WorkerSettings>(
        builder.Configuration.GetSection(WorkerSettings.SectionName));
    builder.Services.AddSingleton<DataRetentionService>();
    builder.Services.AddSingleton<ExchangeRateRefresher>();
    builder.Services.AddHostedService<PriceCheckDispatcher>();
    builder.Services.AddHostedService<PriceMetricsCollector>();
}

builder.Services.AddOphiAuth(builder.Environment, builder.Configuration);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var appUrl = builder.Configuration["APP_URL"];
        var origins = !string.IsNullOrEmpty(appUrl)
            // An Origin header has no trailing slash.
            ? appUrl.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(o => o.TrimEnd('/')).ToArray()
            : ["http://localhost:5173", "http://localhost:3000"];

        policy.WithOrigins(origins)
            .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
            .WithHeaders("Content-Type", "Accept", "X-Requested-With")
            .AllowCredentials();
    });
});

// EnableForHttps left as default false to avoid BREACH-type attacks
builder.Services.AddResponseCompression();

builder.Services
    .AddHealthChecks()
    .AddCheck<DatabaseHealthCheck>("database", tags: ["ready"])
    .AddCheck<ScrapeHealthCheck>("scraping", HealthStatus.Degraded, ["ready"]);

builder.Services.AddOphiForwardedHeaders(builder.Configuration);
builder.Services.AddOphiRateLimiting(builder.Environment);

var app = builder.Build();

if (app.Environment.IsProduction() && AuthSetup.AllowsPlainHttp(app.Configuration["APP_URL"]))
{
    app.Logger.LogWarning(
        "APP_URL is a plain http:// address: session cookies are sent unencrypted, so anyone on the network can take over a session. Use HTTPS where you can");
}

// Ensure database is created and migrated (skip in testing environment, and under `codegen`, which
// only builds the host to generate handler code and must not need a reachable database)
if (!app.Environment.EnvironmentName.Equals("Testing", StringComparison.OrdinalIgnoreCase)
    && !DynamicCodeBuilder.WithinCodegenCommand)
{
    using var scope = app.Services.CreateScope();
    var dbContext = scope.ServiceProvider.GetRequiredService<OphiDbContext>();
    // An index build on a large table outlasts the 30 s query timeout, and would then fail at every start.
    dbContext.Database.SetCommandTimeout(TimeSpan.FromHours(1));
    dbContext.Database.Migrate();
}

// OpenAPI spec at /openapi/v1.json, Scalar UI at /scalar/v1
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
}

// First, so everything downstream — rate-limit partitions, request logging — sees the real client
// IP rather than the proxy (the SvelteKit hook on compose, or any reverse proxy). Trust model: ForwardedHeadersSetup.
app.UseForwardedHeaders();

// Outside everything that can answer or change a status code (exceptions, CSRF, rate limits,
// authorization, API-key scopes), so each request is counted and logged with the status the client got.
app.UseHttpMetrics(); // Prometheus HTTP request metrics
app.UseMiddleware<RequestLoggingMiddleware>();

// Configure middleware (exception handling before compression so error responses are not partially compressed)
app.UseMiddleware<ExceptionMiddleware>();
app.UseMiddleware<SecurityHeadersMiddleware>();
app.UseResponseCompression();

// Skip CSRF and rate limiting in integration test environment
var isTesting = app.Environment.EnvironmentName.Equals("Testing", StringComparison.OrdinalIgnoreCase);
if (!isTesting)
{
    app.UseMiddleware<CsrfMiddleware>();
}

app.UseCors();
// Per-IP guard → authentication → per-user limiters → authorization. RateLimitPipelineTests drive
// this same call; see RateLimitSetup for why the order matters.
app.UseOphiAuthenticationAndRateLimiting(enableRateLimiting: !isTesting);

// After UseAuthentication so the principal exists. NOT skipped in Testing (unlike CSRF/rate limiting): it is a real authorization control
// and the integration tests assert it.
app.UseMiddleware<ApiKeyScopeMiddleware>();

app.MapOphiEndpoints();
app.MapHealthAndMetrics();

// `codegen write` (scripts/wolverine-codegen.sh) goes through JasperFx. Nothing else does: JasperFx parses
// every argument as a command, and WebApplicationFactory passes settings as arguments.
if (DynamicCodeBuilder.WithinCodegenCommand)
{
    return await app.RunJasperFxCommands(args);
}

app.Run();
return 0;

// Expose Program class for integration tests
public partial class Program;
