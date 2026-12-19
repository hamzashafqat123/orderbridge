using System.Text;
using OrderBridge.Core.Security;

namespace OrderBridge.Tests.Unit;

public class WebhookSignatureTests
{
    private const string Secret = "s3cret";
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"id":1001,"name":"#1001"}""");

    [Fact]
    public void Valid_signature_is_accepted()
    {
        var signature = WebhookSignature.Compute(Body, Secret);
        Assert.True(WebhookSignature.Verify(Body, signature, Secret));
    }

    [Fact]
    public void Matches_a_known_hmac_sha256_vector()
    {
        // RFC 4231 test case 2: key "Jefe", data "what do ya want for nothing?"
        var data = Encoding.UTF8.GetBytes("what do ya want for nothing?");
        var expected = Convert.ToBase64String(Convert.FromHexString("5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"));
        Assert.Equal(expected, WebhookSignature.Compute(data, "Jefe"));
    }

    [Fact]
    public void Tampered_body_is_rejected()
    {
        var signature = WebhookSignature.Compute(Body, Secret);
        var tampered = Encoding.UTF8.GetBytes("""{"id":1001,"name":"#9999"}""");
        Assert.False(WebhookSignature.Verify(tampered, signature, Secret));
    }

    [Fact]
    public void Wrong_secret_is_rejected()
    {
        var signature = WebhookSignature.Compute(Body, "other-secret");
        Assert.False(WebhookSignature.Verify(Body, signature, Secret));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not base64 !!")]
    [InlineData("c2hvcnQ=")] // valid base64, wrong length
    public void Missing_or_malformed_header_is_rejected(string? header)
    {
        Assert.False(WebhookSignature.Verify(Body, header, Secret));
    }

    [Fact]
    public void Empty_secret_never_verifies()
    {
        var signature = WebhookSignature.Compute(Body, "");
        Assert.False(WebhookSignature.Verify(Body, signature, ""));
    }
}
