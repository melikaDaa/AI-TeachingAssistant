# ---------- Build stage ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy the full source BEFORE restore/publish.
# The .NET 10 Web SDK only adds framework static web assets (such as
# _framework/blazor.web.js) to the publish endpoints manifest when restore sees
# the Razor/static source. Restoring a csproj-only tree silently omits them, so
# the deployed image renders SSR pages but can never start Blazor Server.
COPY . .

RUN dotnet restore AI.TeachingAssistant.sln \
    && dotnet publish src/AI.TeachingAssistant.Web/AI.TeachingAssistant.Web.csproj \
        -c Release \
        -o /app/publish \
        --no-restore \
    && grep -q '_framework/blazor.web.js' /app/publish/AI.TeachingAssistant.Web.staticwebassets.endpoints.json

# ---------- Runtime stage ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

# Persistent-data root. On Liara mount a Disk at /app/data.
#   SQLite : /app/data/madreseai.db              (SQLITE_PATH — Docker-only default)
#   Media  : /app/data/generated-images          (AI_IMAGE_STORAGE_ROOT)
RUN mkdir -p /app/data/generated-images && chown -R app:app /app/data

COPY --from=build /app/publish .

# Listen on port 80 (Liara default target).
ENV ASPNETCORE_URLS=http://+:80
ENV ASPNETCORE_ENVIRONMENT=Production

# Persist SQLite + generated images on the mounted disk (override anytime in dashboard).
# SQLITE_PATH, NOT ConnectionStrings__Default: baking the panel's variable name into the
# image collides case-insensitively with the dashboard value and can silently win, sending
# writes to this ephemeral path while the panel shows a different database file.
# A dashboard-set ConnectionStrings__Default always takes precedence over this default.
ENV SQLITE_PATH=/app/data/madreseai.db
ENV AI_IMAGE_STORAGE_ROOT=/app/data/generated-images

# REQUIRED secret that must be provided in the hosting dashboard (never baked into the image):
#   InternalAssertion__Secret=<long random value>
#   ForwardedHeaders__KnownProxies=<comma-separated trusted proxy IP addresses>
# The in-process Web→API bridge signs requests with this HMAC secret; without it every
# UI data call (profile, lessons, generation) fails with 401/500 while login still works.
# The in-process API base URL needs no setting: it defaults to this container's loopback port 80.

USER app

EXPOSE 80

ENTRYPOINT ["dotnet", "AI.TeachingAssistant.Web.dll"]
