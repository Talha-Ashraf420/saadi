FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY src/Saadi/Saadi.csproj src/Saadi/
RUN dotnet restore src/Saadi
COPY src/Saadi/ src/Saadi/
RUN dotnet publish src/Saadi -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
USER root
RUN mkdir -p /app/data && chown "$APP_UID" /app/data
COPY --chmod=755 docker-entrypoint.sh /app/docker-entrypoint.sh
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["/app/docker-entrypoint.sh"]
