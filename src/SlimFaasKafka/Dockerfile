# Build context: the repository root, so the shared build settings (Directory.Build.*, Directory.Packages.props, .editorconfig, eng/) apply.
FROM mcr.microsoft.com/dotnet/sdk:11.0.100 AS build
WORKDIR /repo
COPY Directory.Build.props Directory.Build.targets Directory.Packages.props global.json .editorconfig ./
COPY eng/ eng/
COPY src/SlimFaasKafka/SlimFaasKafka.csproj src/SlimFaasKafka/
ARG RELEASE_VERSION=0.0.0-dev.0
ARG SOURCE_REVISION_ID
RUN dotnet restore src/SlimFaasKafka/SlimFaasKafka.csproj \
    -p:RestorePackagesWithLockFile=true
COPY src/SlimFaasKafka/ src/SlimFaasKafka/
RUN dotnet publish src/SlimFaasKafka/SlimFaasKafka.csproj -c Release -o /app/publish --no-restore \
    -p:Version="$RELEASE_VERSION" \
    -p:SourceRevisionId="$SOURCE_REVISION_ID" \
    -p:RestorePackagesWithLockFile=true

# Runtime stage
RUN mkdir -p /app/dependencies && find . -name packages.lock.json -exec cp --parents {} /app/dependencies/ \;

FROM mcr.microsoft.com/dotnet/aspnet:11.0.0 AS final
COPY --from=build /app/dependencies /usr/share/slimfaas/dependencies
WORKDIR /app

COPY --from=build /app/publish ./

# L'API écoute sur 8080
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

USER $APP_UID
ENTRYPOINT ["dotnet", "SlimFaasKafka.dll"]
