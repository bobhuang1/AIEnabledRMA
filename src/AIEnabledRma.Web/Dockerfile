# Build and run the customer-facing wizard.
#
# Multi-stage so the runtime layer carries no SDK. The knowledge base is copied in as content
# because the RAG index reads it from disk relative to the content root.
# Base images are pinned by digest: a tag names whatever was published most recently, and an
# image that changes without a commit is not reproducible. Refresh deliberately.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4 AS build
WORKDIR /src

# Restore against the manifests and their lock files first, so a source-only change does not
# re-resolve. --locked-mode makes a dependency change that was not committed fail this build: without
# it the image resolved whatever the feed offered, which is a set of packages the suite never tested.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY AIEnabledRma.slnx ./
COPY src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj src/AIEnabledRma.Domain/packages.lock.json src/AIEnabledRma.Domain/
COPY src/AIEnabledRma.Data/AIEnabledRma.Data.csproj src/AIEnabledRma.Data/packages.lock.json src/AIEnabledRma.Data/
COPY src/AIEnabledRma.Ai/AIEnabledRma.Ai.csproj src/AIEnabledRma.Ai/packages.lock.json src/AIEnabledRma.Ai/
COPY src/AIEnabledRma.Privacy/AIEnabledRma.Privacy.csproj src/AIEnabledRma.Privacy/packages.lock.json src/AIEnabledRma.Privacy/
COPY src/AIEnabledRma.Http/AIEnabledRma.Http.csproj src/AIEnabledRma.Http/packages.lock.json src/AIEnabledRma.Http/
COPY src/AIEnabledRma.Rag/AIEnabledRma.Rag.csproj src/AIEnabledRma.Rag/packages.lock.json src/AIEnabledRma.Rag/
COPY src/AIEnabledRma.Web/AIEnabledRma.Web.csproj src/AIEnabledRma.Web/packages.lock.json src/AIEnabledRma.Web/
RUN dotnet restore src/AIEnabledRma.Web/AIEnabledRma.Web.csproj --locked-mode

COPY . .
# Declared in this stage, not only beside the label: an ARG does not cross a FROM, and this one is
# what the publish below reads. Without it the property expanded to nothing and every image said
# `unknown` while carrying the right label - the label's ARG is in the runtime stage.
ARG GIT_REVISION=unknown
RUN dotnet publish src/AIEnabledRma.Web -c Release -o /app --no-restore -p:GitRevision=$GIT_REVISION

# The corpus is part of the image, not an optional mount. A host that starts without it answers every
# question as though the corpus said nothing, so fail the build here instead of shipping that — the
# publish step alone does not: a project that stops declaring the content still publishes cleanly.
RUN test -f /app/knowledge-base/REVIEWED.sha256 \
    && find /app/knowledge-base -name '*.md' | grep -q . \
    || (echo "knowledge-base is missing from /app: the publish output carried no corpus" >&2; exit 1)

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
WORKDIR /app

# The Ubuntu base image lags the security archive. On 2026-12-10 it shipped libc6 and libc-bin
# 2.39-0ubuntu8.12 while 2.39-0ubuntu8.13 was published for CVE-2026-136270, and
# scripts/verify-image-scan.sh fails on a HIGH finding that has a fix. --only-upgrade keeps this to
# the packages that already have one, so it is not a general `apt-get upgrade` wearing a pin.
RUN apt-get update \
 && apt-get install -y --only-upgrade libc6 libc-bin \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /app ./

# Data-protection keys live on a named volume. The directory exists here owned by the app user, so
# a new volume mounted on it is writable by the process that runs as $APP_UID.
RUN install -d -o "$APP_UID" -g "$APP_UID" -m 700 /var/lib/rma/keys

# The commit this image was built from. scripts/verify-images.sh passes it and compares the label
# with the checkout, so "is this image from before or after the fix" is a question the image answers
# instead of a question about which build produced it.
ARG GIT_REVISION=unknown
LABEL org.opencontainers.image.revision=$GIT_REVISION

# The app is not root. The image carries no writable state the process needs, so the whole
# filesystem can stay read-only apart from /tmp.
USER $APP_UID
EXPOSE 8080
ENV ASPNETCORE_HTTP_PORTS=8080

ENTRYPOINT ["dotnet", "AIEnabledRma.Web.dll"]
