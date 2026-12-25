# Stage 1: Base for building the .NET API
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS base-api

COPY . /source
WORKDIR /source/ImmichFrame.WebApi

# Set default architecture argument for multi-arch builds
ARG TARGETARCH
ARG VERSION

ENV APP_VERSION=$VERSION

# Restore dependencies with cache, and Kiota, which generates the Immich API client during publish
RUN dotnet restore && dotnet tool restore

# Stage 2: Publish .NET API
FROM base-api AS publish-api

ARG TARGETARCH
ARG VERSION
ENV APP_VERSION=$VERSION

# Publish the app for the target architecture
RUN dotnet publish --runtime linux-${TARGETARCH} --self-contained false -p:AssemblyVersion=$VERSION -o /app

# Stage 3: Build frontend with Node.js
# Pinned to the build platform: this stage's output is architecture-independent
# static assets, so pinning keeps it off QEMU emulation on cross-platform builds
FROM --platform=$BUILDPLATFORM node:22-bookworm-slim AS build-node

USER node
WORKDIR /app
COPY --chown=node:node ./immichFrame.Web/package*.json ./

# Cache npm dependencies
RUN npm ci
COPY --chown=node:node ./immichFrame.Web ./
RUN npm run build && npm prune --omit=dev

# Stage 4: Final production stage
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS final

WORKDIR /app

# Optional: für Diagnostik bei Laufzeit
ARG VERSION
ENV APP_VERSION=$VERSION

# Copy .NET API and frontend assets
COPY --from=publish-api /app ./
COPY --from=build-node /app/build ./wwwroot

# The settings database lives in Config, and DownloadImages keeps its copies of images
# in ImageCache, so both have to be writable by the runtime user - /app itself is not.
# A fresh named volume inherits this ownership; a bind mount keeps the host's, which
# is why the host directory has to be chown'ed to the same uid.
ARG APP_UID=1000
RUN mkdir -p /app/Config /app/ImageCache \
    && chown -R $APP_UID:0 /app/Config /app/ImageCache \
    && chmod -R g+w /app/Config /app/ImageCache

# Set non-privileged user. The group is spelled out because the base image has an account
# of its own at uid 1000, whose groups - sudo among them - the process would otherwise run
# in, instead of the root group the directories above are writable by.
USER $APP_UID:0

ENTRYPOINT ["dotnet", "ImmichFrame.WebApi.dll"]
