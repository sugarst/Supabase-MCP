using GenericMcp.Core;
using GenericMcp.Core.Auth;

namespace GenericMcp.Tests;

/// <summary>
/// 鉴权配置测试：验证 Auth:Mode 的互斥语义与启动 fail-fast 校验。
/// </summary>
public class AuthOptionsTests
{
    private static AuthOptions SupabaseOptions() => new()
    {
        Mode = AuthMode.Supabase,
        Supabase = new SupabaseAuthOptions
        {
            Issuer = "https://ref.supabase.co/auth/v1",
            JwksUrl = "https://ref.supabase.co/auth/v1/.well-known/jwks.json"
        }
    };

    private static AuthOptions KeycloakOptions() => new()
    {
        Mode = AuthMode.Keycloak,
        Keycloak = new KeycloakAuthOptions
        {
            Authority = "https://kc.example.com/realms/mcp",
            Audience = "mcp-gateway",
            JwksUrl = "https://kc.example.com/realms/mcp/protocol/openid-connect/certs"
        }
    };

    [Fact]
    public void Validate_SupabaseMode_PassesWithCompleteConfig()
    {
        SupabaseOptions().Validate();
    }

    [Fact]
    public void Validate_SupabaseAuthServerMode_DoesNotRequireJwksUrl()
    {
        var options = SupabaseOptions();
        options.Supabase.TokenValidation = SupabaseTokenValidation.AuthServer;
        options.Supabase.JwksUrl = string.Empty;
        options.Validate();
    }

    [Fact]
    public void Validate_SupabaseDefaultsToJwksAndRequiresItsUrl()
    {
        var options = SupabaseOptions();
        Assert.Equal(SupabaseTokenValidation.Jwks, options.Supabase.TokenValidation);
        options.Supabase.JwksUrl = "";
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void Validate_KeycloakMode_PassesWithCompleteConfig()
    {
        KeycloakOptions().Validate();
    }

    [Fact]
    public void Validate_SupabaseMode_FailsWhenSectionMissing()
    {
        var options = new AuthOptions { Mode = AuthMode.Supabase };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("Auth:Supabase", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_KeycloakMode_FailsWhenAuthorityMissingRealmsSegment()
    {
        var options = KeycloakOptions();
        options.Keycloak.Authority = "https://kc.example.com";

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("/realms/", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_KeycloakMode_FailsWhenAudienceMissing()
    {
        var options = KeycloakOptions();
        options.Keycloak.Audience = string.Empty;

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("Auth:Keycloak:Audience", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_RejectsUndefinedMode()
    {
        var options = new AuthOptions { Mode = (AuthMode)99 };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("Auth:Mode", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_ModeIsSingleValue_SoTwoIdentitySourcesCannotCoexist()
    {
        // 单值枚举即互斥：即便两个配置节都填了内容，也只有 Mode 指定的那个被校验与注册
        var options = SupabaseOptions();
        options.Keycloak = KeycloakOptions().Keycloak;

        options.Validate(); // 仍按 Mode=Supabase 校验，不报错
        Assert.Equal(AuthMode.Supabase, options.Mode);
    }

    [Fact]
    public void SupabaseOptions_RejectsServiceRoleKey()
    {
        var options = new SupabaseOptions
        {
            Url = "https://ref.supabase.co",
            AnonKey = "service_role_abcdef"
        };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("service_role", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SupabaseOptions_RejectsMissingUrl()
    {
        var options = new SupabaseOptions { AnonKey = "anon_key" };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("Supabase:Url", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sb_secret_forbidden")]
    [InlineData("<anon-key>")]
    [InlineData("arbitrary-string")]
    public void SupabaseOptions_RejectsNonPublicKeys(string key)
    {
        var options = new SupabaseOptions { Url = "https://ref.supabase.co", AnonKey = key };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void SupabaseOptions_AcceptsPublishableKey()
    {
        new SupabaseOptions { Url = "https://ref.supabase.co", AnonKey = "sb_publishable_" + Guid.NewGuid().ToString("N") }.Validate();
    }

    [Theory]
    [InlineData("anon", true)]
    [InlineData("service_role", false)]
    public void SupabaseOptions_ChecksLegacyJwtRole(string role, bool accepted)
    {
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(new byte[32]);
        var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
            key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        var jwt = handler.CreateToken($$"""{"role":"{{role}}"}""", credentials);
        var options = new SupabaseOptions { Url = "https://ref.supabase.co", AnonKey = jwt };
        if (accepted)
        {
            options.Validate();
        }
        else
        {
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
    }

    [Fact]
    public void DatabaseOptions_RejectsOutOfRangeTimeout()
    {
        var options = new DatabaseOptions
        {
            ReadOnlyConnectionString = "Host=localhost;Database=postgres",
            StatementTimeoutMs = 0
        };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }
}
