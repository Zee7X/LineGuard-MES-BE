# LineGuard MES API — container image (PostgreSQL in production, TLS terminated by the platform proxy).
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props LineGuard.sln ./
COPY src/LineGuard.Domain/LineGuard.Domain.csproj src/LineGuard.Domain/
COPY src/LineGuard.Application/LineGuard.Application.csproj src/LineGuard.Application/
COPY src/LineGuard.Infrastructure/LineGuard.Infrastructure.csproj src/LineGuard.Infrastructure/
COPY src/LineGuard.Api/LineGuard.Api.csproj src/LineGuard.Api/
RUN dotnet restore src/LineGuard.Api/LineGuard.Api.csproj
COPY src/ src/
RUN dotnet publish src/LineGuard.Api/LineGuard.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
# ICU + tzdata for the plant time zone (Asia/Jakarta).
RUN apt-get update && apt-get install -y --no-install-recommends tzdata && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_RUNNING_IN_CONTAINER=true \
    ForwardedHeaders__Enabled=true \
    Https__Redirect=false
USER app
EXPOSE 8080
# Cloud platforms inject PORT; default to 8080.
ENTRYPOINT ["sh", "-c", "ASPNETCORE_URLS=http://+:${PORT:-8080} exec dotnet LineGuard.Api.dll"]
