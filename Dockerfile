# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY MoodleAiStudio.csproj ./
RUN dotnet restore MoodleAiStudio.csproj

COPY . ./
RUN dotnet publish MoodleAiStudio.csproj -c Release -o /app/publish --no-restore

# Runtime stage (includes gcc, g++, python3 for fast In-App local execution)
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends gcc g++ libc6-dev python3 \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish ./

ENV ASPNETCORE_ENVIRONMENT=Production
ENV PORT=8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "MoodleAiStudio.dll"]
