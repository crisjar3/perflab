# Build context is the perflab/ root (see docker-compose.yml).
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

# Restore first (better layer caching): copy only project files + shared props.
COPY Directory.Build.props ./
COPY src/PerfLab.Core/PerfLab.Core.csproj src/PerfLab.Core/
COPY src/PerfLab.Api/PerfLab.Api.csproj src/PerfLab.Api/
RUN dotnet restore src/PerfLab.Api/PerfLab.Api.csproj

# Then copy sources and publish.
COPY src/ src/
RUN dotnet publish src/PerfLab.Api/PerfLab.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "PerfLab.Api.dll"]
