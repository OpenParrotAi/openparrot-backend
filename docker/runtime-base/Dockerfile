FROM mcr.microsoft.com/dotnet/aspnet@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4
ARG TARGETARCH
ARG SOURCE_DATE_EPOCH
LABEL org.opencontainers.image.base.name="mcr.microsoft.com/dotnet/aspnet" \
      org.opencontainers.image.base.digest="sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4"
COPY checksums.amd64 checksums.arm64 repair.sh /tmp/openparrot-apt-repair/
RUN sh /tmp/openparrot-apt-repair/repair.sh "$TARGETARCH"
