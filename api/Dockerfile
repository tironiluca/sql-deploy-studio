FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080
RUN apt-get update && apt-get install -y --no-install-recommends git openssh-client && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG HTTP_PROXY
ARG HTTPS_PROXY
ARG NO_PROXY
ENV HTTP_PROXY=${HTTP_PROXY}
ENV HTTPS_PROXY=${HTTPS_PROXY}
ENV NO_PROXY=${NO_PROXY}

WORKDIR /src
COPY . .

# 1) Do a single restore
RUN dotnet restore ./SqlDeploy.Api.csproj --nologo

# 2) Publish WITHOUT restoring again
RUN dotnet publish ./SqlDeploy.Api.csproj -c Release -o /out --no-restore --nologo

FROM base AS final
WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /app/Migrations && mkdir -p /app/logs && mkdir -p /app/data
ENV ASPNETCORE_URLS=http://+:8080
ENTRYPOINT ["dotnet", "SqlDeploy.Api.dll"]
