FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Atlas.csproj ./
RUN dotnet restore
COPY . .
RUN dotnet publish Atlas.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /app/App_Data
ENV ASPNETCORE_ENVIRONMENT=Production
EXPOSE 10000
# Render provides $PORT; fall back to 10000 locally.
CMD ["sh", "-c", "ASPNETCORE_URLS=http://0.0.0.0:${PORT:-10000} exec dotnet Atlas.dll"]
