# Build context is the published OrderMcp.Host directory only.
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
WORKDIR /app
COPY . .
USER 1654
ENTRYPOINT ["dotnet", "OrderMcp.Host.dll"]
