# Build and run the MCP tool server.
#
# The tool server is headless, so the same SDK-build/publish/runtime split as the web host
# applies. Unlike the web host it carries no knowledge-base/: its tools evaluate stored data through
# the repositories, nothing in this process reads the corpus, and the startup check that inspects one
# is registered by AddRag, which this host does not call. Shipping the articles anyway made "the
# image carries the corpus" a true statement about bytes and a false one about behaviour.
# Base images are pinned by digest: a tag names whatever was published most recently, and an
# image that changes without a commit is not reproducible. Refresh deliberately.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4 AS build
WORKDIR /src

# The manifests and their lock files, restored in locked mode: an uncommitted dependency change
# fails this build instead of resolving packages the suite never tested (the RAG image already did
# this; these two did not).
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY AIEnabledRma.slnx ./
COPY src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj src/AIEnabledRma.Domain/packages.lock.json src/AIEnabledRma.Domain/
COPY src/AIEnabledRma.Data/AIEnabledRma.Data.csproj src/AIEnabledRma.Data/packages.lock.json src/AIEnabledRma.Data/
COPY src/AIEnabledRma.Ai/AIEnabledRma.Ai.csproj src/AIEnabledRma.Ai/packages.lock.json src/AIEnabledRma.Ai/
COPY src/AIEnabledRma.Http/AIEnabledRma.Http.csproj src/AIEnabledRma.Http/packages.lock.json src/AIEnabledRma.Http/
COPY src/AIEnabledRma.Rag/AIEnabledRma.Rag.csproj src/AIEnabledRma.Rag/packages.lock.json src/AIEnabledRma.Rag/
COPY src/AIEnabledRma.Mcp/AIEnabledRma.Mcp.csproj src/AIEnabledRma.Mcp/packages.lock.json src/AIEnabledRma.Mcp/
RUN dotnet restore src/AIEnabledRma.Mcp/AIEnabledRma.Mcp.csproj --locked-mode

COPY . .
# Declared in this stage, not only beside the label: an ARG does not cross a FROM, and this one is
# what the publish below reads. Without it the property expanded to nothing and every image said
# `unknown` while carrying the right label - the label's ARG is in the runtime stage.
ARG GIT_REVISION=unknown
RUN dotnet publish src/AIEnabledRma.Mcp -c Release -o /app --no-restore -p:GitRevision=$GIT_REVISION

# The ASP.NET runtime, not the plain one: the same binary serves the streamable HTTP transport,
# which needs the shared framework the stdio path never touches. stdio on this image behaves
# exactly as before — it simply carries a framework it does not use.
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime
WORKDIR /app

# The Ubuntu base image lags the security archive: it shipped libc6 and libc-bin 2.39-0ubuntu8.12
# while 2.39-0ubuntu8.13 was published for CVE-2026-136270. Only the packages that already have a
# fix are upgraded, so this stays a security patch rather than a rebuild of the base's content.
RUN apt-get update \
 && apt-get install -y --only-upgrade libc6 libc-bin \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /app ./

# The commit this image was built from. scripts/verify-images.sh passes it and compares the label
# with the checkout, so "is this image from before or after the fix" is a question the image answers
# instead of a question about which build produced it.
ARG GIT_REVISION=unknown
LABEL org.opencontainers.image.revision=$GIT_REVISION

USER $APP_UID
ENTRYPOINT ["dotnet", "AIEnabledRma.Mcp.dll"]
