using BusinessMcp;
using Microsoft.Extensions.DependencyInjection;

internal static class RegisterFixture
{
    internal static void Configure(IServiceCollection services, FixtureWire wire)
    {
        services.AddSingleton<IHttpClientFactory>(wire);
        BusinessTools.Suite.Register<BusinessTools>(services);
    }
}
