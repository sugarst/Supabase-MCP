# syntax=docker/dockerfile:1

# ---------- build ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 先复制项目文件还原依赖，利用层缓存避免源码变更触发重复 restore
COPY src/GenericMcp.Host/GenericMcp.Host.csproj src/GenericMcp.Host/
COPY src/GenericMcp.Core/GenericMcp.Core.csproj src/GenericMcp.Core/
COPY src/GenericMcp.Tools/GenericMcp.Tools.csproj src/GenericMcp.Tools/
RUN dotnet restore src/GenericMcp.Host/GenericMcp.Host.csproj

COPY src/ src/
RUN dotnet publish src/GenericMcp.Host/GenericMcp.Host.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

# ---------- runtime ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080
USER app

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "GenericMcp.Host.dll"]
