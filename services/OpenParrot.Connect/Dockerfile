FROM mcr.microsoft.com/dotnet/sdk@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4 AS build
USER 0
WORKDIR /src

COPY services/OpenParrot.Shared/OpenParrot.Shared.csproj services/OpenParrot.Shared/
COPY services/OpenParrot.Connect/OpenParrot.Connect.csproj services/OpenParrot.Connect/
RUN dotnet restore services/OpenParrot.Connect/OpenParrot.Connect.csproj

COPY services/OpenParrot.Shared/ services/OpenParrot.Shared/
COPY services/OpenParrot.Connect/ services/OpenParrot.Connect/
RUN dotnet publish services/OpenParrot.Connect/OpenParrot.Connect.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:8e227bc5da6d5e220b6fdc48bb32a795cab6e958ee0d521f47189b58852dbae0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["dotnet", "OpenParrot.Connect.dll"]
