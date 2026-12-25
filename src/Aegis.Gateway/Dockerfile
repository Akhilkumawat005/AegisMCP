FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Aegis.Gateway/Aegis.Gateway.csproj src/Aegis.Gateway/
RUN dotnet restore src/Aegis.Gateway/Aegis.Gateway.csproj
COPY src/Aegis.Gateway/ src/Aegis.Gateway/
RUN dotnet publish src/Aegis.Gateway/Aegis.Gateway.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
COPY --from=build /app/publish .
USER $APP_UID
ENTRYPOINT ["dotnet", "Aegis.Gateway.dll"]