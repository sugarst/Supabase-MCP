using GenericMcp.Core;
using GenericMcp.Core.Auth;

namespace GenericMcp.Tests;

/// <summary>
/// 鉴权配置测试：验证 Auth:Mode 的互斥语义与启动 fail-fast 校验。
/// </summary>
public class AuthOptionsTests
{
    [Theory]
    [InlineData("")]
    [InlineData(";GSS Encryption Mode=Prefer")]
    [InlineData(";GSS Encryption Mode=Disable")]
    public void PasswordConnectionsUseVerifiedTlsWithoutGss(string extra)
    {
        var value = "Host=db;SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt;Password=\"a;b\"" + extra;
        var first = PostgresConnection.Configure(value);
        var result = PostgresConnection.Configure(first.ConnectionString);
        Assert.Equal(Npgsql.GssEncryptionMode.Disable, result.GssEncryptionMode);
        Assert.Equal(Npgsql.SslMode.VerifyFull, result.SslMode);
        Assert.Equal("/tls/ca.crt", result.RootCertificate);
        Assert.Equal("a;b", result.Password);
        Assert.Equal(first.ConnectionString, result.ConnectionString);
    }

    [Theory]
    [InlineData("Host=db")]
    [InlineData("SSL Mode=Require")]
    [InlineData("SSL Mode=VerifyCA")]
    [InlineData("SSL Mode=VerifyFull;GSS Encryption Mode=Require")]
    public void RejectsConflictingTransportPolicy(string value) =>
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.Configure(value));

    [Fact]
    public void ExternalDatabaseTargetIsPinnedForAllRuntimeLogins()
    {
        const string host = "postgres.supabase.svc.cluster.local";
        var db = PostgresConnection.Configure($"Host={host};Port=5432;Database=postgres;SSL Mode=VerifyFull");
        PostgresConnection.VerifyTarget(db, host, "5432", "postgres");
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.VerifyTarget(db, "db", "5432", "postgres"));
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.VerifyTarget(db, host, "6432", "postgres"));
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.VerifyTarget(db, host, "5432", "other"));
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.VerifyTarget(db, host, null, "postgres"));
        db.SslMode = Npgsql.SslMode.Require;
        Assert.Throws<InvalidOperationException>(() => PostgresConnection.VerifyTarget(db, host, "5432", "postgres"));
    }

    public static bool HasTlsFixture => Environment.GetEnvironmentVariable("MCP_TEST_POSTGRES_TLS") == "1";

    [Fact(Skip = "Requires the isolated PostgreSQL TLS fixture", SkipUnless = nameof(HasTlsFixture))]
    public async Task VerifiedTlsSurvivesPhysicalReconnects()
    {
        // The isolated network gives the same test server two aliases. Only db is in the certificate.
        var options = PostgresConnection.Configure(
            "Host=db;Database=postgres;SSL Mode=VerifyFull;Root Certificate=/db/ca.crt;Pooling=false;Timeout=3");
        options.Password = Environment.GetEnvironmentVariable("PGPASSWORD");
        foreach (var login in new[] { "mcp_readonly", "mcp_audit_login", "lab_identity" })
        {
            options.Username = login;
            await using var source = Npgsql.NpgsqlDataSource.Create(options.ConnectionString);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await using var db = await source.OpenConnectionAsync(TestContext.Current.CancellationToken);
                await using var query = db.CreateCommand();
                query.CommandText = "select ssl from pg_stat_ssl where pid=pg_backend_pid()";
                Assert.Equal(true, await query.ExecuteScalarAsync(TestContext.Current.CancellationToken));
            }
        }
        foreach (var host in new[] { "mismatch", "db" })
        {
            options.Host = host;
            if (host == "db") options.RootCertificate = "/db/other.crt";
            await using var db = new Npgsql.NpgsqlConnection(options.ConnectionString);
            var error = await Assert.ThrowsAsync<Npgsql.NpgsqlException>(() => db.OpenAsync(TestContext.Current.CancellationToken));
            Assert.IsType<System.Security.Authentication.AuthenticationException>(error.InnerException);
        }
    }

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
    public void Validate_RejectsRetiredTokenValidationMode()
    {
        var options = SupabaseOptions();
        options.Supabase.TokenValidation = (SupabaseTokenValidation)1;
        Assert.Throws<InvalidOperationException>(options.Validate);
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
            PublishableKey = "service_role_abcdef"
        };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("PublishableKey", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SupabaseOptions_RejectsMissingUrl()
    {
        var options = new SupabaseOptions { PublishableKey = "anon_key" };

        var ex = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("Supabase:Url", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("sb_secret_forbidden")]
    [InlineData("<anon-key>")]
    [InlineData("arbitrary-string")]
    public void SupabaseOptions_RejectsNonPublicKeys(string key)
    {
        var options = new SupabaseOptions { Url = "https://ref.supabase.co", PublishableKey = key };
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void SupabaseOptions_AcceptsPublishableKey()
    {
        new SupabaseOptions { Url = "https://ref.supabase.co", PublishableKey = "sb_publishable_" + Guid.NewGuid().ToString("N") }.Validate();
    }

    [Theory]
    [InlineData("anon", false)]
    [InlineData("service_role", false)]
    public void SupabaseOptions_ChecksLegacyJwtRole(string role, bool accepted)
    {
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        var key = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(new byte[32]);
        var credentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
            key, Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256);
        var jwt = handler.CreateToken($$"""{"role":"{{role}}"}""", credentials);
        var options = new SupabaseOptions { Url = "https://ref.supabase.co", PublishableKey = jwt };
        Assert.Equal(accepted, Record.Exception(options.Validate) == null);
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
