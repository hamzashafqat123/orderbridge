using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Erp;
using OrderBridge.Core.Ports;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OrderBridge.Infrastructure.Erp;

/// <summary>ERP connection and HTTP-level resilience settings (the "Erp" config section).</summary>
public sealed class ErpOptions
{
    public const string Section = "Erp";

    public string BaseUrl { get; set; } = "http://localhost:8202/";
    public string SalesOrderPath { get; set; } = "mock-erp/sales-orders";

    public int AttemptTimeoutSeconds { get; set; } = 3;
    public int TotalTimeoutSeconds { get; set; } = 10;
    public int MaxRetries { get; set; } = 2;
    public int RetryBaseDelayMilliseconds { get; set; } = 200;
    public double BreakerFailureRatio { get; set; } = 0.5;
    public int BreakerMinimumThroughput { get; set; } = 10;
    public int BreakerSamplingSeconds { get; set; } = 30;
    public int BreakerBreakSeconds { get; set; } = 10;
}

/// <summary>Calls the ERP's sales order endpoint. All transport failures become an <see cref="ErpResult"/>.</summary>
public sealed class HttpErpClient(HttpClient http, IOptions<ErpOptions> options, ILogger<HttpErpClient> logger) : IErpClient
{
    public async Task<ErpResult> CreateSalesOrderAsync(SalesOrderPayload payload, string correlationId, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.Serialize(payload, ErpJson.Options);
        using var request = new HttpRequestMessage(HttpMethod.Post, options.Value.SalesOrderPath)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Correlation-Id", correlationId);

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var envelope = await response.Content.ReadFromJsonAsync<SalesOrderCreatedEnvelope>(ErpJson.Options, cancellationToken);
                var number = envelope?.D?.SalesOrder;
                return string.IsNullOrWhiteSpace(number)
                    ? ErpResult.Transient("ERP response did not contain a sales order number.")
                    : ErpResult.Created(number);
            }

            var text = await ReadSnippetAsync(response, cancellationToken);
            var code = (int)response.StatusCode;
            if (code is >= 400 and < 500 and not 408 and not 429)
            {
                logger.LogWarning("ERP rejected sales order with {StatusCode}", code);
                return ErpResult.Rejected($"ERP rejected the order (HTTP {code}): {text}");
            }

            return ErpResult.Transient($"ERP returned HTTP {code} after retries: {text}");
        }
        catch (BrokenCircuitException)
        {
            return ErpResult.Transient("Circuit breaker is open; ERP calls are paused.");
        }
        catch (TimeoutRejectedException)
        {
            return ErpResult.Transient("ERP call timed out.");
        }
        catch (HttpRequestException ex)
        {
            return ErpResult.Transient($"ERP unreachable: {ex.Message}");
        }
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            // Prefer "title: detail" from an RFC 7807 problem body over the raw JSON.
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("title", out var title))
                {
                    text = doc.RootElement.TryGetProperty("detail", out var detail)
                        ? $"{title.GetString()}: {detail.GetString()}"
                        : title.GetString() ?? text;
                }
            }
            catch (JsonException)
            {
                // Not JSON; keep the raw text.
            }

            return text.Length > 300 ? text[..300] : text;
        }
        catch (Exception)
        {
            return "";
        }
    }
}

public static class ErpClientRegistration
{
    /// <summary>
    /// Typed HttpClient with a standard resilience pipeline, outermost first:
    /// total timeout, retry (exponential backoff + jitter), circuit breaker, per-attempt timeout.
    /// </summary>
    public static IHttpClientBuilder AddErpClient(this IServiceCollection services)
    {
        var builder = services.AddHttpClient<IErpClient, HttpErpClient>((sp, http) =>
        {
            var o = sp.GetRequiredService<IOptions<ErpOptions>>().Value;
            http.BaseAddress = new Uri(o.BaseUrl.EndsWith('/') ? o.BaseUrl : o.BaseUrl + "/");
            // Timeouts are owned by the resilience pipeline.
            http.Timeout = Timeout.InfiniteTimeSpan;
        });

        builder.AddResilienceHandler("erp", (pipeline, context) =>
        {
            var o = context.ServiceProvider.GetRequiredService<IOptions<ErpOptions>>().Value;
            pipeline.AddTimeout(TimeSpan.FromSeconds(o.TotalTimeoutSeconds));
            if (o.MaxRetries > 0)
            {
                pipeline.AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = o.MaxRetries,
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true,
                    Delay = TimeSpan.FromMilliseconds(o.RetryBaseDelayMilliseconds),
                });
            }

            pipeline
                .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                {
                    FailureRatio = o.BreakerFailureRatio,
                    MinimumThroughput = o.BreakerMinimumThroughput,
                    SamplingDuration = TimeSpan.FromSeconds(o.BreakerSamplingSeconds),
                    BreakDuration = TimeSpan.FromSeconds(o.BreakerBreakSeconds),
                })
                .AddTimeout(TimeSpan.FromSeconds(o.AttemptTimeoutSeconds));
        });

        return builder;
    }
}
