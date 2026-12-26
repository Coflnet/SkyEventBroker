FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /build
RUN git clone --depth=1 https://github.com/Coflnet/HypixelSkyblock.git dev \
    && git clone --depth=1 https://github.com/Coflnet/SkyBackendForFrontend.git \
    && git clone --depth=1 --branch main https://github.com/Coflnet/SkyFilter.git
WORKDIR /build/sky
COPY SkyBase.csproj SkyBase.csproj
RUN dotnet restore -p:Configuration=Release
COPY . .
RUN dotnet publish SkyBase.csproj -c release -o /app /p:UseAppHost=false /p:PublishReadyToRun=true

FROM ghcr.io/coflnet/aspnet:10.0-noble@sha256:0215c12aa94887b0495fbea515dbbff208916c2328cf7c351c1e35fe3e21365f
COPY --from=build --chown=$APP_UID:$APP_UID /app .

ENTRYPOINT ["dotnet", "SkyBase.dll", "--hostBuilder:reloadConfigOnChange=false"]
