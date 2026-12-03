# Test tools only; this image is never shipped as an application service.
FROM mcr.microsoft.com/dotnet/sdk:10.0
RUN apt-get update \
    && apt-get install -y --no-install-recommends xxd \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /repo
