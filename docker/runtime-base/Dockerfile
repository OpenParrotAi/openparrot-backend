FROM mcr.microsoft.com/dotnet/aspnet@sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e
ARG TARGETARCH
ARG SOURCE_DATE_EPOCH
LABEL org.opencontainers.image.base.name="mcr.microsoft.com/dotnet/aspnet" \
      org.opencontainers.image.base.digest="sha256:bfd912c83295ce66d4b706ebb8541b9f14259b0e76fbb88b2751f58ce2399d2e"
COPY checksums.amd64 checksums.arm64 repair.sh /tmp/openparrot-apt-repair/
RUN sh /tmp/openparrot-apt-repair/repair.sh "$TARGETARCH"
