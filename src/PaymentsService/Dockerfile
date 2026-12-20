# Сборка из корня репозитория: docker build -f src/PaymentsService/Dockerfile .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

# Сначала только csproj — слой restore кешируется, пока не меняются зависимости
COPY Directory.Build.props ./
COPY src/Contracts/Contracts.csproj src/Contracts/
COPY src/BuildingBlocks/BuildingBlocks.csproj src/BuildingBlocks/
COPY src/PaymentsService/PaymentsService.csproj src/PaymentsService/
RUN dotnet restore src/PaymentsService/PaymentsService.csproj

COPY src/ src/
RUN dotnet publish src/PaymentsService/PaymentsService.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "PaymentsService.dll"]
