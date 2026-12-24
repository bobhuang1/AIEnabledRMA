# The operator tool as an image.
#
# The production pack's postgres publishes no port, so the nightly reconciliation sweep cannot run
# from the host's crontab: it runs on the pack's network, as a one-shot container that exits when the
# sweep is done. This is that container's image, and nothing else uses it — the web, mcp and rag
# services each have their own, because each one carries a different set of runtime dependencies.
#
# Base images are pinned by digest, the same pair the web image uses: a tag names whatever was
# published most recently, and an image that changes without a commit is not reproducible.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4 AS build
WORKDIR /src

# Restore against the manifests and their lock files first, so a source-only change does not
# re-resolve, and --locked-mode makes a dependency change that was not committed fail this build.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY AIEnabledRma.slnx ./
COPY src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj src/AIEnabledRma.Domain/packages.lock.json src/AIEnabledRma.Domain/
COPY src/AIEnabledRma.Data/AIEnabledRma.Data.csproj src/AIEnabledRma.Data/packages.lock.json src/AIEnabledRma.Data/
COPY src/AIEnabledRma.Ai/AIEnabledRma.Ai.csproj src/AIEnabledRma.Ai/packages.lock.json src/AIEnabledRma.Ai/
COPY src/AIEnabledRma.Privacy/AIEnabledRma.Privacy.csproj src/AIEnabledRma.Privacy/packages.lock.json src/AIEnabledRma.Privacy/
COPY src/AIEnabledRma.Http/AIEnabledRma.Http.csproj src/AIEnabledRma.Http/packages.lock.json src/AIEnabledRma.Http/
COPY src/AIEnabledRma.Rag/AIEnabledRma.Rag.csproj src/AIEnabledRma.Rag/packages.lock.json src/AIEnabledRma.Rag/
COPY tools/DbAdmin/AIEnabledRma.Tools.DbAdmin.csproj tools/DbAdmin/packages.lock.json tools/DbAdmin/
RUN dotnet restore tools/DbAdmin/AIEnabledRma.Tools.DbAdmin.csproj --locked-mode

COPY . .
RUN dotnet publish tools/DbAdmin -c Release -o /app --no-restore

# The runtime layer carries no SDK. DbAdmin is a console tool, but it is built against
# Microsoft.AspNetCore.App (configuration and hosting come from there), so aspnet is the smaller of
# the two runtime images that can start it.
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
WORKDIR /app

# The Ubuntu base image lags the security archive: it shipped libc6 and libc-bin 2.39-0ubuntu8.12
# while 2.39-0ubuntu8.13 was published for CVE-2026-136270. Only the packages that already have a
# fix are upgraded, so this stays a security patch rather than a rebuild of the base's content.
RUN apt-get update \
 && apt-get install -y --only-upgrade libc6 libc-bin \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /app ./

# The commit this image was built from, so "was last night's sweep running the fix" is a question the
# image answers rather than a question about which build produced it.
ARG GIT_REVISION=unknown
LABEL org.opencontainers.image.revision=$GIT_REVISION

# Not root, and the tool writes nothing to disk: its output is the review items it files.
USER $APP_UID

ENTRYPOINT ["dotnet", "AIEnabledRma.Tools.DbAdmin.dll"]
