FROM mcr.microsoft.com/dotnet/sdk@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
USER 0
WORKDIR /src

COPY services/OpenParrot.Shared/OpenParrot.Shared.csproj services/OpenParrot.Shared/
COPY services/OpenParrot.Session/OpenParrot.Session.csproj services/OpenParrot.Session/
RUN dotnet restore services/OpenParrot.Session/OpenParrot.Session.csproj

COPY services/OpenParrot.Shared/ services/OpenParrot.Shared/
COPY services/OpenParrot.Session/ services/OpenParrot.Session/
RUN dotnet publish services/OpenParrot.Session/OpenParrot.Session.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM ghcr.io/openparrotai/openparrot-dotnet-runtime-base@sha256:5e2eca7e8d3de63b71ceac098780ae0016392ab4f3cdc04c7980a62fd6f5abc3 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER 10001:10001
ENTRYPOINT ["dotnet", "OpenParrot.Session.dll"]
