FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src

COPY global.json ./
COPY backend/Directory.Build.props backend/
COPY backend/Directory.Packages.props backend/
COPY backend/OpsPilot.Worker/OpsPilot.Worker.csproj backend/OpsPilot.Worker/
COPY backend/OpsPilot.Application/OpsPilot.Application.csproj backend/OpsPilot.Application/
COPY backend/OpsPilot.Domain/OpsPilot.Domain.csproj backend/OpsPilot.Domain/
COPY backend/OpsPilot.Infrastructure/OpsPilot.Infrastructure.csproj backend/OpsPilot.Infrastructure/
COPY backend/OpsPilot.Integrations/OpsPilot.Integrations.csproj backend/OpsPilot.Integrations/
RUN dotnet restore backend/OpsPilot.Worker/OpsPilot.Worker.csproj

COPY backend/ backend/
COPY datasets/simulated-logs/ datasets/simulated-logs/
RUN dotnet publish backend/OpsPilot.Worker/OpsPilot.Worker.csproj --configuration $BUILD_CONFIGURATION --no-restore --output /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /out ./
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["sh", "-c", "ASPNETCORE_URLS=http://+:${PORT:-8080} exec dotnet OpsPilot.Worker.dll"]
