using System.Text.Json.Serialization;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.OpenApi.Models;
using OrderBridge.Api;
using OrderBridge.Api.Endpoints;
using OrderBridge.Api.MockErp;
using OrderBridge.Infrastructure;
using OrderBridge.Infrastructure.Data;

var builder = WebApplication.CreateBuilder(args);

// Structured logging. Scopes carry CorrelationId / OrderId into every log line.
builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment())
    builder.Logging.AddSimpleConsole(o => { o.IncludeScopes = true; o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });
else
    builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);

builder.Services.AddOptions<ShopOptions>()
    .Bind(builder.Configuration.GetSection(ShopOptions.Section))
    .Validate(o => !string.IsNullOrWhiteSpace(o.WebhookSecret), "Shop:WebhookSecret must be set (see .env.example).")
    .ValidateOnStart();
builder.Services.AddOptions<MockErpOptions>().Bind(builder.Configuration.GetSection(MockErpOptions.Section));
builder.Services.AddSingleton<MockErpState>();

builder.Services.AddOrderBridgeInfrastructure(builder.Configuration);

builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.Configure<Microsoft.AspNetCore.Mvc.JsonOptions>(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "OrderBridge API",
        Version = "v1",
        Description = "Syncs eCommerce orders into an ERP as sales orders: signed webhooks in, " +
                      "transactional outbox, queue, resilient ERP client, dead letters and replay.",
    });
    var xml = Path.Combine(AppContext.BaseDirectory, "OrderBridge.Api.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});
builder.Services.AddHealthChecks().AddDbContextCheck<OrderBridgeDbContext>("database");

var app = builder.Build();

await app.Services.InitializeDatabaseAsync(seed: app.Configuration.GetValue("Demo:Seed", false));

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseSwagger();
app.UseSwaggerUI(c => c.DocumentTitle = "OrderBridge API");

app.MapWebhookEndpoints();
app.MapOrderEndpoints();
app.MapDeadLetterEndpoints();
app.MapMetricsEndpoints();
if (app.Configuration.GetValue("MockErp:Enabled", true))
    app.MapMockErpEndpoints();
if (app.Configuration.GetValue("Demo:Enabled", false))
    app.MapDemoEndpoints();

app.MapHealthChecks("/health", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    ResponseWriter = (context, report) =>
    {
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsJsonAsync(new
        {
            status = report.Status.ToString(),
            checks = report.Entries.ToDictionary(e => e.Key, e => e.Value.Status.ToString()),
        });
    },
    ResultStatusCodes =
    {
        [HealthStatus.Healthy] = StatusCodes.Status200OK,
        [HealthStatus.Degraded] = StatusCodes.Status200OK,
        [HealthStatus.Unhealthy] = StatusCodes.Status503ServiceUnavailable,
    },
}).WithTags("Health");

app.Run();

/// <summary>Entry point marker for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
