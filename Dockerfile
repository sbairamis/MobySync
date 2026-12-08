# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build

ARG TARGETARCH

WORKDIR /source

COPY MobySync.csproj ./
RUN dotnet restore MobySync.csproj -a $TARGETARCH

COPY . .
RUN dotnet publish MobySync.csproj -c Release -a $TARGETARCH --no-restore -p:UseAppHost=false -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS final

LABEL org.opencontainers.image.source="https://github.com/sbairamis/MobySync" \
      org.opencontainers.image.description="Lightweight Docker container auto-updater with dependency ordering and automated rollbacks" \
      org.opencontainers.image.licenses="MIT"

RUN apk add --no-cache tzdata && mkdir -p /app/creds

ENV DOTNET_gcServer=0 \
    DOTNET_EnableDiagnostics=0

WORKDIR /app

COPY --from=build /app .

EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=10s --start-period=30s --start-interval=5s --retries=3 \
    CMD ["wget", "--no-verbose", "--tries=1", "--spider", "http://127.0.0.1:8080/health"]

ENTRYPOINT ["dotnet", "MobySync.dll"]
