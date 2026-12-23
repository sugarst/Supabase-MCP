#!/bin/sh
# Run inside a fresh .NET 10 SDK container. Only the package feed is required.
set -eu
work=$(mktemp -d)
cd "$work"
export NUGET_PACKAGES="$work/packages"
cat > NuGet.Config <<'EOF'
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="/feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="local"><package pattern="GenericMcp.Core" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
EOF
cat > Consumer.csproj <<'EOF'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="GenericMcp.Core" Version="[$(CoreVersion)]" />
  </ItemGroup>
</Project>
EOF
cat > Program.cs <<'EOF'
using GenericMcp.Core;
using GenericMcp.Core.Auth;
using GenericMcp.Core.Auditing;
using GenericMcp.Core.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
// Resolve the provider without fetching any keys or using real credentials.
builder.Services.Configure<AuthOptions>(options =>
{
    options.Supabase.Issuer = "https://auth.example.invalid";
    options.Supabase.JwksUrl = "https://auth.example.invalid/.well-known/jwks.json";
});
builder.Services.AddSingleton<IAuthProvider, SupabaseAuthProvider>();
builder.Services.AddSingleton<IAuditSink, LoggingAuditSink>();
builder.Services.AddSingleton<IRateLimiter, ToolRateLimiter>();
builder.Services.AddSingleton<ToolGuard>();
await using var app = builder.Build();
app.Urls.Add("http://127.0.0.1:0");
await app.StartAsync();
_ = app.Services.GetRequiredService<IAuthProvider>();
_ = app.Services.GetRequiredService<ToolGuard>();
await app.StopAsync();
Console.WriteLine("PASS standalone Core consumer, auth, audit and rate limiting");
EOF
dotnet publish Consumer.csproj -c Release -p:CoreVersion="${1:?Core version required}" -o out
dotnet out/Consumer.dll
