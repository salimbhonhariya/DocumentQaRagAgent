# Builds the React app and the API into one image. Build from the repository root:
#   docker build -f src/Api/Dockerfile -t docqa .

FROM node:25-alpine AS web
WORKDIR /web
COPY src/Web/package.json src/Web/package-lock.json ./
RUN npm ci --no-fund --no-audit
COPY src/Web/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /repo
COPY global.json Directory.Build.props ./
COPY src/Api/DocQa.Api.csproj src/Api/
RUN dotnet restore src/Api/DocQa.Api.csproj
COPY src/Api/ src/Api/
RUN dotnet publish src/Api/DocQa.Api.csproj --configuration Release --no-restore --output /out

# Chiseled image: no shell or package manager, and runs as a non-root user.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled
WORKDIR /app
COPY --from=api /out ./
COPY --from=web /web/dist ./wwwroot
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "DocQa.Api.dll"]
