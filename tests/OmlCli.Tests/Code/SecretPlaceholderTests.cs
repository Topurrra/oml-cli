using OmlCodeMode.Security;

namespace OmlCli.Tests.Code;

// A value that only stands where a secret would go ("test", "none", "local") is not a secret: masking it hides whether a
// real value is set. Only the whole value counts, so a real secret that starts like a placeholder is still masked.
public class SecretPlaceholderTests
{
    [Theory]
    [InlineData("test")]
    [InlineData("NONE")]
    [InlineData("'local'")]
    [InlineData(" changeme ")]
    [InlineData("ollama")]
    [InlineData("")]
    public void Placeholders_are_not_secrets(string value) =>
        Assert.True(GatewaySecretFirewall.IsPlaceholderValue(value));

    [Theory]
    [InlineData("lm-studio-prod-99")]
    [InlineData("testing123")]
    [InlineData("s3cr3t-Pa55")]
    public void Real_values_stay_secrets(string value) =>
        Assert.False(GatewaySecretFirewall.IsPlaceholderValue(value));

    [Fact]
    public void A_database_url_keeps_a_placeholder_password_and_masks_a_real_one()
    {
        var firewall = GatewaySecretFirewall.Default;

        var placeholder = firewall.Redact("postgres://app:test@localhost/db", out var none);
        var real = firewall.Redact("postgres://app:Xq9-real-pass@db.example.com/db", out var one);

        Assert.Equal("postgres://app:test@localhost/db", placeholder);
        Assert.Equal(0, none);
        Assert.Equal("postgres://app:[REDACTED]@db.example.com/db", real);
        Assert.Equal(1, one);
    }
}
