FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY global.json ./
COPY backend/Directory.Build.props backend/
COPY backend/Directory.Packages.props backend/
COPY backend/OpsPilot.Api/OpsPilot.Api.csproj backend/OpsPilot.Api/
COPY backend/OpsPilot.Application/OpsPilot.Application.csproj backend/OpsPilot.Application/
COPY backend/OpsPilot.Domain/OpsPilot.Domain.csproj backend/OpsPilot.Domain/
COPY backend/OpsPilot.Infrastructure/OpsPilot.Infrastructure.csproj backend/OpsPilot.Infrastructure/
COPY backend/OpsPilot.Integrations/OpsPilot.Integrations.csproj backend/OpsPilot.Integrations/
COPY backend/OpsPilot.Migrations/OpsPilot.Migrations.csproj backend/OpsPilot.Migrations/
# The API does not reference the migration tool, so restore it separately for its --no-restore publish below.
RUN dotnet restore backend/OpsPilot.Api/OpsPilot.Api.csproj \
    && dotnet restore backend/OpsPilot.Migrations/OpsPilot.Migrations.csproj

COPY backend/ backend/
COPY infrastructure/sql/ infrastructure/sql/
COPY datasets/simulated-logs/ datasets/simulated-logs/
RUN dotnet publish backend/OpsPilot.Api/OpsPilot.Api.csproj --configuration $BUILD_CONFIGURATION --no-restore --output /out/api
RUN dotnet publish backend/OpsPilot.Migrations/OpsPilot.Migrations.csproj --configuration $BUILD_CONFIGURATION --no-restore --output /out/migrations

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /out/api ./
COPY --from=build /out/migrations /migrations/
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER $APP_UID
# RUN_MIGRATIONS_ON_START=true applies schema migrations before the API starts, for hosts without a pre-deploy
# step (render.free.yaml). The tool holds an advisory lock, so concurrent starts are safe. Off by default.
ENTRYPOINT ["sh", "-c", "if [ \"$RUN_MIGRATIONS_ON_START\" = \"true\" ]; then /migrations/OpsPilot.Migrations || exit 1; fi; ASPNETCORE_URLS=http://+:${PORT:-8080} exec dotnet OpsPilot.Api.dll"]
