# SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
# SPDX-License-Identifier: LGPL-3.0-only

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.100-resolute@sha256:df45bb838cf806ad4436aac1bf2246187824dd6b87c7c6d08b35238a33a57112 AS build

ARG BUILD_CONFIG=release
ARG CI=true
ARG COMMIT_HASH
ARG SOURCE_DATE_EPOCH
ARG TARGETARCH

WORKDIR /nethermind

COPY src/Nethermind src/Nethermind
COPY Directory.*.props .
COPY Directory.Build.targets global.json nuget.config ./

# The source-only build context has no Git repository for Source Link to query.
RUN arch=$([ "$TARGETARCH" = "amd64" ] && echo "x64" || echo "$TARGETARCH") && \
  dotnet restore src/Nethermind/Nethermind.LightClient/Nethermind.LightClient.csproj -a "$arch" -p:SaveDiskSpace=true && \
  dotnet publish src/Nethermind/Nethermind.LightClient/Nethermind.LightClient.csproj \
    -c "$BUILD_CONFIG" -a "$arch" -o /publish --no-restore --no-self-contained \
    -p:SaveDiskSpace=true -p:SourceRevisionId="$COMMIT_HASH" \
    -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -warnaserror && \
  sh src/Nethermind/Nethermind.LightClient/Deployment/trim-publish.sh /publish

FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-resolute@sha256:529e320c926237e4e65460db697c580d8f83c0c573bb340e6846a7e8d46cb8bf AS native-deps

RUN apt-get update && \
  apt-get install -y --no-install-recommends curl && \
  curl -fsSL https://packages.microsoft.com/config/ubuntu/26.04/packages-microsoft-prod.deb -o /tmp/packages-microsoft-prod.deb && \
  echo "b2e7c6b9328e0c6a68bfe5d0045be90ceb192b32e0ca906c6c529b9012726f39  /tmp/packages-microsoft-prod.deb" | sha256sum -c - && \
  dpkg -i /tmp/packages-microsoft-prod.deb && \
  apt-get update && \
  apt-get install -y --no-install-recommends libmsquic=2.6.3 && \
  install -d /rootfs/usr/lib /rootfs/usr/share/doc/libnuma1 && \
  install -d -m 700 /volume/data && \
  cp -a /usr/lib/*/libmsquic.so.* /usr/lib/*/libnuma.so.1* /rootfs/usr/lib/ && \
  cp /usr/share/doc/libnuma1/copyright /rootfs/usr/share/doc/libnuma1/

FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-resolute-chiseled@sha256:d65614f569196c51b093c6ca79cd15c05ca048ab3b7308add972d04b225500c8

ARG COMMIT_HASH=unknown
ARG VERSION=unknown
ARG BUILD_TIMESTAMP=1970-01-01T00:00:00Z

LABEL org.opencontainers.image.title="Nethermind Light Client" \
  org.opencontainers.image.description="Ethereum light client with verified P2P state and local JSON-RPC." \
  org.opencontainers.image.vendor="Demerzel Solutions Limited" \
  org.opencontainers.image.licenses="LGPL-3.0-only" \
  org.opencontainers.image.url="https://github.com/NethermindEth/nethermind/tree/master/src/Nethermind/Nethermind.LightClient/Deployment" \
  org.opencontainers.image.documentation="https://github.com/NethermindEth/nethermind/blob/master/src/Nethermind/Nethermind.LightClient/Deployment/README.md" \
  org.opencontainers.image.source="https://github.com/NethermindEth/nethermind" \
  org.opencontainers.image.version="$VERSION" \
  org.opencontainers.image.revision="$COMMIT_HASH" \
  org.opencontainers.image.created="$BUILD_TIMESTAMP"

WORKDIR /nethermind-light-client

ENV AllowedHosts="localhost;127.0.0.1;[::1];light-client" \
  ASPNETCORE_HTTP_PORTS="" \
  ASPNETCORE_URLS=http://0.0.0.0:8545 \
  data-dir=/data \
  beacon-port=9050 \
  beacon-quic-port=9051 \
  execution-port=30303

COPY --from=native-deps /rootfs/ /
COPY --from=native-deps --chown=app:app /volume/ /
COPY --from=build /publish .

USER $APP_UID

VOLUME /data

EXPOSE 8545 30303 30303/udp 9050 9050/udp 9051/udp

HEALTHCHECK --interval=30s --timeout=5s --start-period=30s --retries=3 \
  CMD ["./Nethermind.LightClient", "--health-check"]

ENTRYPOINT ["./Nethermind.LightClient"]
