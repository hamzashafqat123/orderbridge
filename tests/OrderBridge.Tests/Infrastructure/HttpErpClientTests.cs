using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Ports;
using OrderBridge.Infrastructure.Erp;

namespace OrderBridge.Tests.Infrastructure;

/// <summary>Exercises the real typed HttpClient + Polly pipeline against a stub handler (no network).</summary>
public class HttpErpClientTests
{
    private sealed class StubHandler(Func<int, HttpStatusCode> status) : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public string? LastCorrelationId { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref _calls);
            LastCorrelationId = request.Headers.TryGetValues("X-Correlation-Id", out var v) ? v.Single() : null;
            var code = status(call);
            var body = code == HttpStatusCode.Created
                ? """{"d":{"SalesOrder":"0000012345"}}"""
                : """{"title":"nope"}""";
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static IErpClient Build(StubHandler handler, Action<ErpOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<ErpOptions>().Configure(o =>
        {
            o.BaseUrl = "http://erp.test/";
            o.RetryBaseDelayMilliseconds = 1;
            o.MaxRetries = 2;
            o.BreakerMinimumThroughput = 100;
            configure?.Invoke(o);
        });
        services.AddErpClient().ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider().GetRequiredService<IErpClient>();
    }

    private static readonly OrderBridge.Core.Erp.SalesOrderPayload Payload = new SalesOrderMapper(TestData.Mapping()).Map(TestData.Order());

    [Fact]
    public async Task Retries_transient_errors_then_returns_the_document_number()
    {
        var handler = new StubHandler(call => call < 3 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created);

        var result = await Build(handler).CreateSalesOrderAsync(Payload, "corr-42", default);

        Assert.True(result.Success);
        Assert.Equal("0000012345", result.DocumentNumber);
        Assert.Equal(3, handler.Calls);
        Assert.Equal("corr-42", handler.LastCorrelationId);
    }

    [Fact]
    public async Task Gives_up_after_the_configured_retries_with_a_transient_result()
    {
        var handler = new StubHandler(_ => HttpStatusCode.ServiceUnavailable);

        var result = await Build(handler).CreateSalesOrderAsync(Payload, "c", default);

        Assert.False(result.Success);
        Assert.False(result.IsPermanent);
        Assert.Equal(3, handler.Calls); // 1 call + 2 retries
        Assert.EndsWith("nope", result.Error); // problem+json title, not the raw body
    }

    [Fact]
    public async Task Client_errors_are_permanent_and_not_retried()
    {
        var handler = new StubHandler(_ => HttpStatusCode.BadRequest);

        var result = await Build(handler).CreateSalesOrderAsync(Payload, "c", default);

        Assert.True(result.IsPermanent);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Circuit_breaker_opens_and_stops_calling_the_erp()
    {
        var handler = new StubHandler(_ => HttpStatusCode.InternalServerError);
        var client = Build(handler, o =>
        {
            o.MaxRetries = 0;
            o.BreakerMinimumThroughput = 2;
            o.BreakerFailureRatio = 0.5;
            o.BreakerBreakSeconds = 30;
        });

        await client.CreateSalesOrderAsync(Payload, "c", default);
        await client.CreateSalesOrderAsync(Payload, "c", default);
        var third = await client.CreateSalesOrderAsync(Payload, "c", default);

        Assert.Equal(2, handler.Calls);
        Assert.Contains("Circuit breaker", third.Error);
    }
}
