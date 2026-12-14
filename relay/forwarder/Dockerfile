# remoteflash relay image: .NET master + C++ forwarder.
#
# One image carries both binaries; compose (or the command line) picks the
# role. The master is a framework-dependent .NET 11 app with no native apphost,
# published for the target architecture. The forwarder needs libuv and libsodium.
#
# Build context is the repository root:
#   docker build -f relay/forwarder/Dockerfile -t remoteflash-relay .

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS masterbuild
WORKDIR /src
COPY global.json relay/master/RemoteflashMaster.csproj ./
RUN dotnet restore RemoteflashMaster.csproj
COPY relay/master/*.html relay/master/*.css relay/master/*.js relay/master/*.cs ./
COPY relay/master/Properties ./Properties
COPY relay/master/Http ./Http
COPY relay/master/Plans ./Plans
COPY relay/master/Resources ./Resources
COPY relay/master/vendor ./vendor
RUN dotnet publish RemoteflashMaster.csproj -c Release -o /out --no-restore -p:UseAppHost=false

FROM debian:bookworm-slim AS cppbuild
RUN apt-get update \
  && apt-get install -y --no-install-recommends g++ cmake make libuv1-dev libsodium-dev ca-certificates \
  && rm -rf /var/lib/apt/lists/*

WORKDIR /src
COPY CMakeLists.txt ./
COPY cmake/RemoteflashLibuv.cmake cmake/RemoteflashSodium.cmake ./cmake/
COPY core/include ./core/include
COPY relay/forwarder ./relay/forwarder

RUN cmake -B build \
      -DCMAKE_BUILD_TYPE=Release \
      -DREMOTEFLASH_BUILD_HOST=OFF \
      -DREMOTEFLASH_BUILD_AVALONIA_FFI=OFF \
      -DREMOTEFLASH_BUILD_TESTS=OFF \
      -DREMOTEFLASH_BUILD_MASTER=OFF \
  && cmake --build build --target remoteflash_forwarder --parallel

FROM debian:bookworm-slim AS standalone
RUN apt-get update \
  && apt-get install -y --no-install-recommends libuv1 libsodium23 \
  && rm -rf /var/lib/apt/lists/*
COPY --from=cppbuild /src/build/bin/remoteflash_forwarder /usr/local/bin/remoteflash_forwarder
WORKDIR /data
VOLUME ["/data"]
EXPOSE 47811/udp 47811/tcp 47813/udp
ENTRYPOINT ["remoteflash_forwarder"]

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS relay
RUN apt-get update \
  && apt-get install -y --no-install-recommends libuv1 libsodium23 ca-certificates \
  && rm -rf /var/lib/apt/lists/*
COPY --from=masterbuild /out /app
COPY --from=cppbuild /src/build/bin/remoteflash_forwarder /usr/local/bin/remoteflash_forwarder
# Framework-dependent publish has no native apphost; keep the usual command
# name so compose files and the smoke test stay unchanged.
RUN printf '#!/bin/sh\nexec dotnet /app/remoteflash_master.dll "$@"\n' \
      > /usr/local/bin/remoteflash_master \
  && chmod 0755 /usr/local/bin/remoteflash_master

# The account signing key directory lives here; mount a volume to keep it
# across upgrades. Device bindings, accounts and audit events are in PostgreSQL.
WORKDIR /data
VOLUME ["/data"]

# 47810/udp: master discovery. 47811/udp: forwarder data plane.
# 47812/udp: master NAT probe. 8080/tcp: customer API. 8081/tcp: private console.
EXPOSE 47810/udp 47811/udp 47812/udp 8080/tcp 8081/tcp
# The master needs --deployment-id, --public-addr, --admin-addr, --account-dir,
# the forwarder and admin secrets and REMOTEFLASH_POSTGRES; compose supplies
# them. Without them the image only prints the usage text.
CMD ["remoteflash_master"]
