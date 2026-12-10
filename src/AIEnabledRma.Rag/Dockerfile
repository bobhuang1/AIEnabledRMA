# Build and run AIEnabledRma.Rag.
#
# Base images are pinned by digest (refresh them deliberately, not by accident) and the restore is
# locked to the committed packages.lock.json files. The runtime runs as the image's non-root user
# and is meant to run with a read-only root filesystem (docker-compose.prod.yml).
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:bef136a371963aaa46ec97882845ef6f54dec15728bb4b128b1c2a400ffbc9b4 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props ./
COPY AIEnabledRma.slnx ./
COPY src/AIEnabledRma.Domain/AIEnabledRma.Domain.csproj src/AIEnabledRma.Domain/packages.lock.json src/AIEnabledRma.Domain/
COPY src/AIEnabledRma.Privacy/AIEnabledRma.Privacy.csproj src/AIEnabledRma.Privacy/packages.lock.json src/AIEnabledRma.Privacy/
COPY src/AIEnabledRma.Rag/AIEnabledRma.Rag.csproj src/AIEnabledRma.Rag/packages.lock.json src/AIEnabledRma.Rag/
RUN dotnet restore src/AIEnabledRma.Rag/AIEnabledRma.Rag.csproj --locked-mode

COPY . .
# The revision is published into the assembly, not only written as a label: the host logs it at
# startup, and the log is what an operator has when the image is all they can reach. It travels as an
# MSBuild property because that is what the csproj's AssemblyMetadata item reads; a build that was
# given nothing keeps the project's own `unknown`.
ARG GIT_REVISION=unknown
RUN dotnet publish src/AIEnabledRma.Rag -c Release -o /app --no-restore -p:GitRevision=$GIT_REVISION

# This host reads the corpus from its content root, so a publish that lost it starts cleanly and
# answers "no evidence" forever. The web image has had this guard since the corpus first went
# missing; the RAG image is the other host that reads it, and it had none.
RUN test -f /app/knowledge-base/REVIEWED.sha256 \
    && find /app/knowledge-base -name '*.md' | grep -q . \
    || (echo "knowledge-base is missing from /app: the publish output carried no corpus" >&2; exit 1)


# Chiseled runtime: no shell, no package manager, no debugger. This host opens one database and reads
# one corpus, so every one of those is surface a compromise gets and nothing this process uses. The
# digest is the linux/amd64 entry for 10.0-noble-chiseled — a tag would move under the next pull, and
# a digest for another architecture would not run here at all.
#
# The absence of a shell is why scripts/verify-images.sh reads the corpus with `docker cp` and mounts a
# damaged one instead of deleting a file inside the image.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:7c625e44e5d588b4d7b2a913e94ca4bd5098ce47442da404829e4c7936a764e1 AS chiseled

# That chiseled digest ships libc6 2.39-0ubuntu8.9, and 2.39-0ubuntu8.13 is published for
# CVE-2026-136270, so scripts/verify-image-scan.sh fails this image on a HIGH finding that has a fix.
# A chiseled image has no shell and no package manager to upgrade with, so the fixed package is
# unpacked in a stage that has both and copied over, with the package record patched to match: the
# files and the record move together, and the runtime gains nothing that can run.
#
# This stage is legitimate only while the base is behind LIBC6_FIXED, and the check below is what
# retires it: the day the chiseled digest carries that version, the build stops and says to remove
# the stage and refresh the digest. Without that check the patch would stay, copying a package over a
# base that already has it and hiding the fact that it is no longer needed.
FROM ubuntu:24.04@sha256:168a88cc61bdd95c8f871e3903d4e0a525e340c2b28a70dadd6d1503ecc7c391 AS libc6
ARG LIBC6_FIXED=2.39-0ubuntu8.13
COPY --from=chiseled /var/lib/dpkg/status /tmp/status
RUN apt-get update \
 && mkdir -p /patch/var/lib/dpkg \
 && cd /tmp \
 && base=$(sed -n "/^Package: libc6$/,/^$/ s/^Version: //p" /tmp/status | head -n 1) \
 && if dpkg --compare-versions "$base" ge "$LIBC6_FIXED"; then \
      echo "chiseled base carries libc6 $base, which already includes the fix for CVE-2026-136270 ($LIBC6_FIXED)." >&2; \
      echo "Remove the libc6 stage from this Dockerfile, refresh the chiseled digest, and run scripts/verify-image-scan.sh." >&2; \
      exit 1; \
    fi \
 && apt-get download libc6 \
 && dpkg-deb -x libc6_*_amd64.deb /patch \
 && version=$(dpkg-deb -f libc6_*_amd64.deb Version) \
 && cp /tmp/status /patch/var/lib/dpkg/status \
 && sed -i "/^Package: libc6$/,/^$/ s|^Version: .*|Version: $version|" /patch/var/lib/dpkg/status

FROM chiseled AS runtime
WORKDIR /app
COPY --from=libc6 /patch/ /
COPY --from=build /app ./

# The commit this image was built from, compared with the checkout by scripts/verify-images.sh.
ARG GIT_REVISION=unknown
LABEL org.opencontainers.image.revision=$GIT_REVISION

# The readiness probe is the image's own runtime — `dotnet AIEnabledRma.Rag.dll --health-check` —
# rather than a shell, so nothing above is added back to answer it. See HealthProbe.cs.
USER $APP_UID
EXPOSE 8080
ENV ASPNETCORE_HTTP_PORTS=8080

ENTRYPOINT ["dotnet", "AIEnabledRma.Rag.dll"]
