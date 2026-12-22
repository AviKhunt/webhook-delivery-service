# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS restored
WORKDIR /source
COPY . .
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/Hookline.Api \
 && dotnet restore src/Hookline.Worker \
 && dotnet restore tools/Hookline.Simulator

# Separate stages, so Docker builds them side by side and skips the ones a target does not need.
FROM restored AS publish-api
RUN --mount=type=cache,target=/root/.nuget/packages dotnet publish src/Hookline.Api --no-restore -c Release -o /out

FROM restored AS publish-worker
RUN --mount=type=cache,target=/root/.nuget/packages dotnet publish src/Hookline.Worker --no-restore -c Release -o /out

FROM restored AS publish-simulator
RUN --mount=type=cache,target=/root/.nuget/packages dotnet publish tools/Hookline.Simulator --no-restore -c Release -o /out

# Chiseled images contain only .NET and what it needs: no shell, no package manager, and a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS base
WORKDIR /app
ENV DOTNET_EnableDiagnostics=0 \
    Logging__Console__FormatterName=json

FROM base AS api
COPY --from=publish-api /out .
EXPOSE 8080
HEALTHCHECK --interval=10s --timeout=5s --start-period=20s CMD ["dotnet", "Hookline.Api.dll", "healthcheck"]
ENTRYPOINT ["dotnet", "Hookline.Api.dll"]

FROM base AS worker
COPY --from=publish-worker /out .
ENTRYPOINT ["dotnet", "Hookline.Worker.dll"]

FROM base AS simulator
COPY --from=publish-simulator /out .
EXPOSE 9090
ENTRYPOINT ["dotnet", "Hookline.Simulator.dll"]
