# ---------- build ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src

# 先按锁文件还原 Host 及其传递引用，源码变更时复用还原层。
COPY Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY src/GenericMcp.Host/GenericMcp.Host.csproj src/GenericMcp.Host/packages.lock.json src/GenericMcp.Host/
COPY src/GenericMcp.Core/GenericMcp.Core.csproj src/GenericMcp.Core/packages.lock.json src/GenericMcp.Core/
COPY src/GenericMcp.Tools/GenericMcp.Tools.csproj src/GenericMcp.Tools/packages.lock.json src/GenericMcp.Tools/
RUN dotnet restore src/GenericMcp.Host/GenericMcp.Host.csproj --locked-mode

COPY LICENSE NOTICE Directory.Build.targets ./
COPY samples/OrderExtension/OrderExtension.targets samples/OrderExtension/
COPY samples/OrderExtension/Host/ samples/OrderExtension/Host/
COPY src/ src/
RUN dotnet publish src/GenericMcp.Host/GenericMcp.Host.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# ---------- runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0.16 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080
USER app

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "GenericMcp.Host.dll"]
