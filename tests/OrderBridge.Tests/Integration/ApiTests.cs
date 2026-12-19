using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using OrderBridge.Core.Ports;

namespace OrderBridge.Tests.Integration;

/// <summary>End-to-end through the real host: webhook, outbox, queue, worker, API. Only the ERP is faked.</summary>
public class ApiTests
{
    private static async Task<JsonElement> GetJson(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<Guid> PostOrderAsync(HttpClient client, long id, params string[] skus)
    {
        var response = await client.SendAsync(TestData.SignedWebhook(TestData.Json(TestData.Order(id, "DE", skus)), OrderBridgeFactory.Secret));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid();
    }

    private static Task<JsonElement> WaitForStatusAsync(HttpClient client, Guid orderId, string status) =>
        TestData.EventuallyAsync(() => GetJson(client, $"/api/orders/{orderId}"),
            d => d.GetProperty("order").GetProperty("status").GetString() == status);

    [Fact]
    public async Task Unsigned_webhook_is_rejected_with_problem_details()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/webhooks/orders",
            new StringContent(TestData.Json(TestData.Order()), Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Signature_from_a_different_secret_is_rejected()
    {
        using var factory = new OrderBridgeFactory();
        var response = await factory.CreateClient().SendAsync(TestData.SignedWebhook(TestData.Json(TestData.Order()), "wrong-secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Invalid_order_returns_validation_problem()
    {
        using var factory = new OrderBridgeFactory();
        var order = TestData.Order();
        order.LineItems.Clear();

        var response = await factory.CreateClient().SendAsync(TestData.SignedWebhook(TestData.Json(order), OrderBridgeFactory.Secret));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(problem.GetProperty("errors").TryGetProperty("line_items", out _));
    }

    [Fact]
    public async Task Signed_webhook_is_synced_end_to_end_and_duplicates_are_ignored()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();
        var json = TestData.Json(TestData.Order(7001));

        var first = await client.SendAsync(TestData.SignedWebhook(json, OrderBridgeFactory.Secret, "wh-7001"));
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.True(first.Headers.Contains("X-Correlation-Id"));
        var orderId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("orderId").GetGuid();

        var detail = await WaitForStatusAsync(client, orderId, "Synced");
        Assert.Matches(@"^\d{10}$", detail.GetProperty("order").GetProperty("erpDocumentNumber").GetString());
        Assert.Equal(1, detail.GetProperty("attempts").GetArrayLength());
        Assert.Equal("1010", detail.GetProperty("salesOrder").GetProperty("SalesOrganization").GetString());

        var again = await client.SendAsync(TestData.SignedWebhook(json, OrderBridgeFactory.Secret, "wh-7001"));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.True((await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("duplicate").GetBoolean());
        Assert.Equal(1, factory.Erp.Calls);
    }

    [Fact]
    public async Task Failing_erp_leads_to_dead_letter_and_replay_recovers_it()
    {
        using var factory = new OrderBridgeFactory();
        factory.Erp.Behavior = _ => ErpResult.Transient("HTTP 503");
        var client = factory.CreateClient();

        var orderId = await PostOrderAsync(client, 7002);
        var dead = await WaitForStatusAsync(client, orderId, "DeadLettered");
        Assert.Equal(3, dead.GetProperty("attempts").GetArrayLength());

        var letters = await GetJson(client, "/api/dead-letters");
        var letter = letters.EnumerateArray().Single();
        Assert.Equal("MaxAttemptsExceeded", letter.GetProperty("reason").GetString());

        factory.Erp.Behavior = _ => factory.Erp.Succeed();
        var replay = await client.PostAsync($"/api/dead-letters/{letter.GetProperty("id").GetGuid()}/replay", null);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);

        var synced = await WaitForStatusAsync(client, orderId, "Synced");
        Assert.Equal(4, synced.GetProperty("attempts").GetArrayLength());
        Assert.Equal(0, (await GetJson(client, "/api/dead-letters")).GetArrayLength());

        var secondReplay = await client.PostAsync($"/api/dead-letters/{letter.GetProperty("id").GetGuid()}/replay", null);
        Assert.Equal(HttpStatusCode.Conflict, secondReplay.StatusCode);
    }

    [Fact]
    public async Task Unmapped_sku_is_dead_lettered_without_erp_calls()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();

        var orderId = await PostOrderAsync(client, 7003, "GIFT-CARD-50");
        var detail = await WaitForStatusAsync(client, orderId, "DeadLettered");

        Assert.Equal("ValidationFailed", detail.GetProperty("attempts")[0].GetProperty("status").GetString());
        Assert.Equal(0, factory.Erp.Calls);
    }

    [Fact]
    public async Task Orders_list_and_metrics_reflect_processing()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();
        var a = await PostOrderAsync(client, 7010);
        var b = await PostOrderAsync(client, 7011, "GIFT-CARD-50");
        await WaitForStatusAsync(client, a, "Synced");
        await WaitForStatusAsync(client, b, "DeadLettered");

        var list = await GetJson(client, "/api/orders");
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        var filtered = await GetJson(client, "/api/orders?status=Synced");
        Assert.Equal(1, filtered.GetProperty("total").GetInt32());

        var metrics = await GetJson(client, "/api/metrics");
        Assert.Equal(1, metrics.GetProperty("synced").GetInt32());
        Assert.Equal(1, metrics.GetProperty("failed").GetInt32());
        Assert.Equal(0, metrics.GetProperty("pending").GetInt32());
        Assert.Equal(1, metrics.GetProperty("openDeadLetters").GetInt32());
    }

    [Fact]
    public async Task Bad_paging_and_unknown_order_return_problems()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/orders?pageSize=1000")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/orders/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task Simulate_creates_orders_that_flow_through_the_pipeline()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();

        var response = await client.PostAsync("/api/demo/simulate?count=5", null);
        response.EnsureSuccessStatusCode();

        await TestData.EventuallyAsync(() => GetJson(client, "/api/metrics"),
            m => m.GetProperty("synced").GetInt32() + m.GetProperty("failed").GetInt32() == 5);
    }

    [Fact]
    public async Task Mock_erp_returns_an_sap_style_document_number_and_config_is_validated()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();

        var put = await client.PutAsJsonAsync("/api/config/mock-erp", new { failureRate = 0.0, latencyMs = 0 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var bad = await client.PutAsJsonAsync("/api/config/mock-erp", new { failureRate = 2.0, latencyMs = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var payload = new OrderBridge.Core.Mapping.SalesOrderMapper(TestData.Mapping()).Map(TestData.Order());
        var created = await client.PostAsync("/mock-erp/sales-orders",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Matches(@"^\d{10}$", body.GetProperty("d").GetProperty("SalesOrder").GetString());

        await client.PutAsJsonAsync("/api/config/mock-erp", new { failureRate = 1.0, latencyMs = 0 });
        var failed = await client.PostAsync("/mock-erp/sales-orders",
            new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
    }

    [Fact]
    public async Task Health_swagger_and_demo_page_are_served()
    {
        using var factory = new OrderBridgeFactory();
        var client = factory.CreateClient();

        var health = await GetJson(client, "/health");
        Assert.Equal("Healthy", health.GetProperty("status").GetString());

        var swagger = await GetJson(client, "/swagger/v1/swagger.json");
        Assert.True(swagger.GetProperty("paths").TryGetProperty("/webhooks/orders", out _));

        var page = await client.GetStringAsync("/");
        Assert.Contains("OrderBridge", page);
    }
}
