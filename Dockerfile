# Stage 1: Build & Publish .NET 10 Web App
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY MinecraftAdmin.csproj ./
RUN dotnet restore

COPY . ./
RUN dotnet publish MinecraftAdmin.csproj -c Release -o /app/publish /p:UseAppHost=false

# Stage 2: Runtime Image
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production
ENV MC_SERVER_DIR=/mc-server

COPY --from=build /app/publish ./
RUN sed -i 's/\r$//' /app/scripts/install-ubuntu-control.sh && chmod +x /app/scripts/install-ubuntu-control.sh

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD bash -c 'exec 3<>/dev/tcp/127.0.0.1/8080 && printf "GET /health HTTP/1.0\r\nHost: localhost\r\n\r\n" >&3 && grep -q healthy <&3'

ENTRYPOINT ["dotnet", "MinecraftAdmin.dll"]
