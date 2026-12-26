using BusinessMcp;
using Microsoft.Extensions.DependencyInjection;

internal static class RegisterFixture
{
    internal static void Configure(IServiceCollection services, FixtureWire wire)
    {
        services.AddSingleton(new SingleReadClient(wire.CreateClient("fixture"), BusinessTools.Binding));
        BusinessTools.Register(services);
    }
}
