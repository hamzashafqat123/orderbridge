# Build
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props OrderBridge.sln ./
COPY src/OrderBridge.Core/OrderBridge.Core.csproj src/OrderBridge.Core/
COPY src/OrderBridge.Infrastructure/OrderBridge.Infrastructure.csproj src/OrderBridge.Infrastructure/
COPY src/OrderBridge.Api/OrderBridge.Api.csproj src/OrderBridge.Api/
RUN dotnet restore src/OrderBridge.Api/OrderBridge.Api.csproj
COPY src/ src/
RUN dotnet publish src/OrderBridge.Api/OrderBridge.Api.csproj -c Release -o /app --no-restore

# Run
FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
ENV Urls=http://+:8202 \
    ASPNETCORE_HTTP_PORTS=
EXPOSE 8202
USER app
ENTRYPOINT ["dotnet", "OrderBridge.Api.dll"]
