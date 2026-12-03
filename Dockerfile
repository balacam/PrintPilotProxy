# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY src/PrintPilotProxy.Core/PrintPilotProxy.Core.csproj src/PrintPilotProxy.Core/
COPY src/PrintPilotProxy.Proxy/PrintPilotProxy.Proxy.csproj src/PrintPilotProxy.Proxy/
COPY src/PrintPilotProxy.Infrastructure/PrintPilotProxy.Infrastructure.csproj src/PrintPilotProxy.Infrastructure/
COPY src/PrintPilotProxy.Service/PrintPilotProxy.Service.csproj src/PrintPilotProxy.Service/
COPY src/PrintPilotProxy.Cli/PrintPilotProxy.Cli.csproj src/PrintPilotProxy.Cli/

RUN dotnet restore src/PrintPilotProxy.Service/PrintPilotProxy.Service.csproj \
 && dotnet restore src/PrintPilotProxy.Cli/PrintPilotProxy.Cli.csproj

COPY src/ src/

RUN dotnet publish src/PrintPilotProxy.Service/PrintPilotProxy.Service.csproj \
    -c Release --no-restore -p:GenerateDocumentationFile=false -p:DebugType=none \
    -o /app/service \
 && dotnet publish src/PrintPilotProxy.Cli/PrintPilotProxy.Cli.csproj \
    -c Release --no-restore -p:GenerateDocumentationFile=false -p:DebugType=none \
    -o /app/cli

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS final

RUN groupadd --system printpilotproxy \
 && useradd --system --gid printpilotproxy --no-create-home --home-dir /data --shell /usr/sbin/nologin printpilotproxy \
 && mkdir -p /opt/printpilotproxy/service /opt/printpilotproxy/cli /data \
 && chown -R printpilotproxy:printpilotproxy /data \
 && chmod 0750 /data

COPY --from=build /app/service /opt/printpilotproxy/service
COPY --from=build /app/cli /opt/printpilotproxy/cli
RUN chmod 0755 /opt/printpilotproxy/service/PrintPilotProxy.Service /opt/printpilotproxy/cli/PrintPilotProxy.Cli \
 && ln -s /opt/printpilotproxy/cli/PrintPilotProxy.Cli /usr/local/bin/printpilotproxy

ENV PRINTPILOTPROXY_ROOT=/data \
    HOME=/data \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

VOLUME ["/data"]
EXPOSE 3128/tcp
EXPOSE 37421/udp

USER printpilotproxy
WORKDIR /opt/printpilotproxy/service

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD ["/usr/local/bin/printpilotproxy", "status"]

ENTRYPOINT ["/opt/printpilotproxy/service/PrintPilotProxy.Service"]
