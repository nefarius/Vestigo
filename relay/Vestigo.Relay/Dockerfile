# Build from the repository root:
# docker build -f relay/Vestigo.Relay/Dockerfile -t vestigo-relay .
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot AS publish
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props nuget.config ./
COPY tunnel/Vestigo.Tunnel/*.cs tunnel/Vestigo.Tunnel/*.csproj tunnel/Vestigo.Tunnel/
COPY relay/Vestigo.Relay/*.cs relay/Vestigo.Relay/*.csproj relay/Vestigo.Relay/
RUN dotnet publish relay/Vestigo.Relay/Vestigo.Relay.csproj -c Release -o /out \
    && install -d -m 0700 /staging/data \
    && touch /staging/data/.keep

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled
WORKDIR /app
COPY --from=publish --chown=1654:1654 /staging/ /
COPY --from=publish /out/vestigo-relay ./
ENV ASPNETCORE_URLS=http://+:8080 \
    Relay__RegistryPath=/data/nodes.json
VOLUME ["/data"]
EXPOSE 8080
USER 1654:1654
ENTRYPOINT ["/app/vestigo-relay"]
