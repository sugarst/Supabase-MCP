FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY publish/ ./
USER $APP_UID
ENTRYPOINT ["dotnet", "BizSeed.Host.dll"]
