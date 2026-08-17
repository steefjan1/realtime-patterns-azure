FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY RealtimePatterns.csproj ./
RUN dotnet restore
COPY . ./
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./

# Do not set ASPNETCORE_URLS here. It overrides the Kestrel endpoint section in
# appsettings.json, which is where the per-port protocols are defined.
#
# Port 8080 serves HTTP, SSE and WebSockets over HTTP/1.1.
# Port 8081 serves gRPC over h2c.
#
# Cleartext HTTP/2 needs an explicit Http2 protocol setting. Http1AndHttp2
# falls back to HTTP/1.1 without TLS, because negotiation depends on ALPN.
# Container Apps terminates TLS at the ingress and forwards cleartext, so the
# container never sees a TLS handshake to negotiate over.
EXPOSE 8080
EXPOSE 8081

ENTRYPOINT ["dotnet", "RealtimePatterns.dll"]
