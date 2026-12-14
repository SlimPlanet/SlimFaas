FROM mcr.microsoft.com/dotnet/aspnet:11.0.0
COPY artifacts/traffic-e2e/fibonacci/ /function/
COPY artifacts/streams-kind/runtime/ /app/
WORKDIR /app
USER $APP_UID
ENTRYPOINT ["dotnet", "SlimFaas.dll"]
