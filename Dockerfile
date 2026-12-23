# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS restored
WORKDIR /source

# Project files first, so packages are only downloaded again when one of these changes.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/Hookline.Api/*.csproj src/Hookline.Api/
COPY src/Hookline.Contracts/*.csproj src/Hookline.Contracts/
COPY src/Hookline.Core/*.csproj src/Hookline.Core/
COPY src/Hookline.Dashboard/*.csproj src/Hookline.Dashboard/
COPY src/Hookline.Infrastructure/*.csproj src/Hookline.Infrastructure/
COPY src/Hookline.Worker/*.csproj src/Hookline.Worker/
COPY tools/Hookline.Simulator/*.csproj tools/Hookline.Simulator/
RUN dotnet restore src/Hookline.Api \
 && dotnet restore src/Hookline.Worker \
 && dotnet restore tools/Hookline.Simulator
COPY . .

# Separate stages, so Docker builds them side by side and skips the ones a target does not need.
FROM restored AS publish-api
RUN dotnet publish src/Hookline.Api --no-restore -c Release -o /out

FROM restored AS publish-worker
RUN dotnet publish src/Hookline.Worker --no-restore -c Release -o /out

FROM restored AS publish-simulator
RUN dotnet publish tools/Hookline.Simulator --no-restore -c Release -o /out

# Chiseled images contain only .NET and what it needs: no shell, no package manager, and a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS base
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0 \
    Logging__Console__FormatterName=json

FROM base AS worker
COPY --from=publish-worker /out .
ENTRYPOINT ["dotnet", "Hookline.Worker.dll"]

FROM base AS simulator
COPY --from=publish-simulator /out .
EXPOSE 9090
ENTRYPOINT ["dotnet", "Hookline.Simulator.dll"]

# Last, so this is what "docker build" makes without a target.
FROM base AS api
COPY --from=publish-api /out .
EXPOSE 8080
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s CMD ["dotnet", "Hookline.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Hookline.Api.dll"]
