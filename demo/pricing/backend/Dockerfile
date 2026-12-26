# The build context is the repository root (the backend references the library from src/):
#   docker build -f demo/pricing/backend/Dockerfile -t athena-demo-pricing-api .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build

# The library builds its Trino SQL parser with ANTLR at build time, and ANTLR needs a Java runtime.
RUN apt-get update \
    && apt-get install -y --no-install-recommends default-jre-headless \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /repo

# The project files first, so that the restore layer is cached until a package changes.
COPY src/HotChocolate.Data.Athena/HotChocolate.Data.Athena.csproj src/HotChocolate.Data.Athena/
COPY src/HotChocolate.Data.Athena.Analyzers/HotChocolate.Data.Athena.Analyzers.csproj src/HotChocolate.Data.Athena.Analyzers/
COPY demo/pricing/backend/Demo.Api.csproj demo/pricing/backend/
RUN dotnet restore demo/pricing/backend/Demo.Api.csproj

COPY src/HotChocolate.Data.Athena src/HotChocolate.Data.Athena
COPY src/HotChocolate.Data.Athena.Analyzers src/HotChocolate.Data.Athena.Analyzers
COPY demo/pricing/backend demo/pricing/backend
RUN dotnet publish demo/pricing/backend/Demo.Api.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .

ENV ASPNETCORE_URLS=http://+:8080 \
    Trino__Url=http://trino:8080

EXPOSE 8080
ENTRYPOINT ["dotnet", "Demo.Api.dll"]
