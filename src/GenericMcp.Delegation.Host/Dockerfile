FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props NuGet.Config LICENSE NOTICE ./
COPY src/GenericMcp.Delegation.Host/*.csproj src/GenericMcp.Delegation.Host/packages.lock.json src/GenericMcp.Delegation.Host/
RUN dotnet restore src/GenericMcp.Delegation.Host --locked-mode
COPY Directory.Build.targets ./
COPY src/GenericMcp.Delegation.Host/ src/GenericMcp.Delegation.Host/
COPY src/GenericMcp.Core/Auth/JwksTokenValidator.cs src/GenericMcp.Core/Auth/
COPY src/GenericMcp.Host/PostgresConnection.cs src/GenericMcp.Host/CatalogFiles.cs src/GenericMcp.Host/OptionalTelemetry.cs src/GenericMcp.Host/
RUN dotnet publish src/GenericMcp.Delegation.Host -c Release --no-restore -p:UseAppHost=false -o /output

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
WORKDIR /app
COPY --from=build /output .
USER 1654:1654
EXPOSE 8080 8081
ENTRYPOINT ["dotnet", "GenericMcp.Delegation.Host.dll"]
