using GenericMcp.Delegation;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace GenericMcp.Delegation.Tests;

public sealed class DeveloperPortalTests
{
    private const string Origin = "https://console.test";
    private static readonly string Csrf = new('a', 43);

    [Theory]
    [InlineData("/console",true)]
    [InlineData("/console/login/callback",true)]
    [InlineData("/console/agent/callback",true)]
    [InlineData("/console/ui/tokens",true)]
    [InlineData("/console/uis",false)]
    [InlineData("/console/api/tokens",false)]
    [InlineData("/console/permissions.mjs",true)]
    [InlineData("/console/other.js",false)]
    [InlineData("/mcp",false)]
    public void BrowserRoutesRemainSeparate(string path, bool expected) =>
        Assert.Equal(expected, DeveloperPortal.Route(new PathString(path)));

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("https://console.test.example.org")]
    [InlineData("http://console.test")]
    [InlineData("https://console.test:444")]
    public void RejectForeignOriginEvenWithCorrectNonce(string? origin)
    {
        var request = new DefaultHttpContext().Request;
        request.Headers.Origin = origin;
        request.Headers["X-Mcp-Csrf"] = Csrf;
        Assert.Throws<Rejected>(() => DeveloperPortal.CheckOrigin(request,Origin,Csrf));
    }

    [Fact]
    public void RequireExactlyOneOriginAndMatchingNonce()
    {
        var request = new DefaultHttpContext().Request;
        request.Headers.Origin = Origin;
        Assert.Throws<Rejected>(() => DeveloperPortal.CheckOrigin(request,Origin,Csrf));
        request.Headers["X-Mcp-Csrf"] = new string('b',43);
        Assert.Throws<Rejected>(() => DeveloperPortal.CheckOrigin(request,Origin,Csrf));
        request.Headers["X-Mcp-Csrf"] = Csrf;
        DeveloperPortal.CheckOrigin(request,Origin,Csrf);
        request.Headers.Append("X-Mcp-Csrf",Csrf);
        Assert.Throws<Rejected>(() => DeveloperPortal.CheckOrigin(request,Origin,Csrf));
        request.Headers["X-Mcp-Csrf"] = Csrf;
        request.Headers.Append("Origin",Origin);
        Assert.Throws<Rejected>(() => DeveloperPortal.CheckOrigin(request,Origin,Csrf));
    }

    [Fact]
    public void ProtectBrowserContentAndDisableByDefault()
    {
        var cfg = new Settings(new ConfigurationBuilder().Build());
        Assert.False(cfg.Portal);
        var response = new DefaultHttpContext().Response;
        DeveloperPortal.Headers(response);
        Assert.Equal("no-store",response.Headers.CacheControl);
        Assert.Equal("no-referrer",response.Headers["Referrer-Policy"]);
        var policy = response.Headers.ContentSecurityPolicy.ToString();
        Assert.Contains("frame-ancestors 'none'",policy);
        Assert.DoesNotContain("unsafe-inline",policy);
        foreach (var file in new[] { "index.html", "app.css", "app.js", "permissions.mjs" })
        {
            using var stream = typeof(DeveloperPortal).Assembly.GetManifestResourceStream("Portal." + file);
            Assert.NotNull(stream);
            Assert.True(stream.Length > 0);
        }
    }
}
