using System.Globalization;
using Microsoft.Extensions.Options;
using OrderBridge.Api.Endpoints;
using OrderBridge.Core.Erp;

namespace OrderBridge.Api.MockErp;

public sealed class MockErpOptions
{
    public const string Section = "MockErp";
    public bool Enabled { get; set; } = true;
    public double FailureRate { get; set; } = 0.1;
    public int LatencyMs { get; set; } = 150;
    public long FirstDocumentNumber { get; set; } = 12_345;
}

/// <summary>Runtime-adjustable behaviour of the built-in mock ERP (failure rate and latency).</summary>
public sealed class MockErpState
{
    private readonly object _gate = new();
    private double _failureRate;
    private int _latencyMs;
    private long _nextDocument;

    public MockErpState(IOptions<MockErpOptions> options)
    {
        _failureRate = options.Value.FailureRate;
        _latencyMs = options.Value.LatencyMs;
        _nextDocument = options.Value.FirstDocumentNumber - 1;
    }

    public MockErpSettings Settings
    {
        get { lock (_gate) return new MockErpSettings(_failureRate, _latencyMs); }
    }

    public void Update(MockErpSettings settings)
    {
        lock (_gate)
        {
            _failureRate = settings.FailureRate;
            _latencyMs = settings.LatencyMs;
        }
    }

    /// <summary>SAP document numbers (VBELN) are 10 characters, zero-padded.</summary>
    public string NextDocumentNumber() =>
        Interlocked.Increment(ref _nextDocument).ToString("D10", CultureInfo.InvariantCulture);
}

public static class MockErpEndpoints
{
    public static void MapMockErpEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/mock-erp/sales-orders", CreateSalesOrderAsync)
            .WithTags("Mock ERP")
            .WithSummary("Stand-in for an SAP sales order create API (OData-style response)")
            .Produces(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        var config = app.MapGroup("/api/config/mock-erp").WithTags("Mock ERP");
        config.MapGet("/", (MockErpState state) => Results.Ok(state.Settings))
            .WithSummary("Current mock ERP failure rate and latency")
            .Produces<MockErpSettings>();
        config.MapPut("/", (MockErpSettings settings, MockErpState state) =>
            {
                var errors = new Dictionary<string, string[]>();
                if (settings.FailureRate is < 0 or > 1) errors["failureRate"] = ["failureRate must be between 0 and 1."];
                if (settings.LatencyMs is < 0 or > 10_000) errors["latencyMs"] = ["latencyMs must be between 0 and 10000."];
                if (errors.Count > 0) return Results.ValidationProblem(errors);
                state.Update(settings);
                return Results.Ok(state.Settings);
            })
            .WithSummary("Change the mock ERP failure rate (0..1) and latency (ms)")
            .Produces<MockErpSettings>()
            .ProducesValidationProblem();
    }

    private static async Task<IResult> CreateSalesOrderAsync(SalesOrderPayload payload, MockErpState state, CancellationToken ct)
    {
        var settings = state.Settings;
        if (settings.LatencyMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settings.LatencyMs * (0.5 + Random.Shared.NextDouble())), ct);

        if (Random.Shared.NextDouble() < settings.FailureRate)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "ERP temporarily unavailable", detail: "Simulated failure from the mock ERP.");

        if (string.IsNullOrWhiteSpace(payload.SoldToParty) || string.IsNullOrWhiteSpace(payload.SalesOrganization) || payload.Items.Count == 0)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                title: "Invalid sales order", detail: "SoldToParty, SalesOrganization and at least one item are required.");

        var number = state.NextDocumentNumber();
        var body = new
        {
            d = new
            {
                SalesOrder = number,
                payload.SalesOrderType,
                payload.SalesOrganization,
                payload.DistributionChannel,
                payload.OrganizationDivision,
                payload.SoldToParty,
                payload.PurchaseOrderByCustomer,
                payload.TransactionCurrency,
                TotalNetAmount = payload.Items.Sum(i => i.NetPriceAmount * i.RequestedQuantity).ToString("F2", CultureInfo.InvariantCulture),
                CreationDate = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            },
        };
        return Results.Json(body, ErpJson.Options, statusCode: StatusCodes.Status201Created);
    }
}
