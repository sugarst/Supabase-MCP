FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
WORKDIR /app
COPY . .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER 1654:1654
ENTRYPOINT ["dotnet", "GenericMcp.Host.dll"]
