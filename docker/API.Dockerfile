# syntax = devthefuture/dockerfile-x

# The avatar processor, which the API runs for every uploaded avatar. Alpine's Rust targets musl, so the
# binary is statically linked and needs nothing from the runtime image.
FROM rust:1.100.1-alpine3.24 AS build-avatar-processor
WORKDIR /src
# build-base is the C compiler for libwebp, which the processor encodes with and carries the source of
RUN apk add --no-cache musl-dev build-base

COPY --link AvatarProcessor/Cargo.toml AvatarProcessor/Cargo.lock ./
COPY --link AvatarProcessor/src/ src/
RUN cargo build --release --locked

FROM ./docker/Base.Dockerfile#build-common AS build-api

COPY --link API/*.csproj API/
RUN dotnet restore API/API.csproj

COPY --link API/. API/

# After everything that doesn't depend on it, because it changes with every commit. Common is already
# built, and --no-dependencies keeps the hash from causing it to be built again.
ARG GIT_COMMIT_SHA=unknown
# The avatar processor comes from its own stage above, this one has no cargo
RUN dotnet publish --no-restore --no-dependencies -c Release -p:SourceRevisionId=$GIT_COMMIT_SHA -p:SkipAvatarProcessorBuild=true API/API.csproj -o /app

# final is the final runtime stage for running the app
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.24 AS final-api
WORKDIR /app

COPY docker/entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh
RUN apk update && apk add --no-cache openssl libmsquic

COPY --link --from=build-api /app .
COPY --link --from=build-avatar-processor /src/target/release/openshock-avatar-processor .
COPY docker/appsettings.API.json /app/appsettings.Container.json

ENTRYPOINT ["/bin/ash", "/entrypoint.sh", "OpenShock.API.dll"]
