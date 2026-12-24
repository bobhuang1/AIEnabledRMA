using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// Durable release evidence and optional image signing. The manifest script is run with a fake
/// <c>docker</c> so its JSON shape and hashing are proven without building an image; the signing
/// paths of <c>scripts/push-images.sh</c> are proven the same way, including a real push path to
/// fake docker and cosign commands. The workflow is asserted to attach the evidence to a release
/// only from a tag or a manual run, never from a pull request.
/// </summary>
public sealed class ReleaseEvidenceTests
{
    [Fact]
    public void The_release_manifest_records_image_ids_revisions_and_sbom_hashes()
    {
        var directory = Directory.CreateTempSubdirectory("rma-release-manifest-");

        try
        {
            var sbomDir = Path.Combine(directory.FullName, "sbom");
            Directory.CreateDirectory(sbomDir);
            var sboms = new Dictionary<string, string>
            {
                ["web"] = "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"web\"}}}\n",
                ["mcp"] = "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"mcp\"}}}\n",
                ["rag"] = "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"rag\"}}}\n",
                ["dbadmin"] = "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"dbadmin\"}}}\n",
            };
            foreach (var (name, content) in sboms)
            {
                File.WriteAllText(Path.Combine(sbomDir, $"{name}.cdx.json"), content);
            }

            var docker = FakeDocker(directory.FullName);
            var manifest = Path.Combine(directory.FullName, "release-manifest.json");

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["v1.2.3"],
                new Dictionary<string, string>
                {
                    ["DOCKER"] = docker.Replace('\\', '/'),
                    ["SBOM_DIR"] = sbomDir.Replace('\\', '/'),
                    ["MANIFEST_PATH"] = manifest.Replace('\\', '/'),
                    ["GIT_REVISION"] = "deadbeefcafe",
                });

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("release manifest:", output, StringComparison.Ordinal);
            Assert.True(File.Exists(manifest), "the manifest file was not written.");

            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            var root = json.RootElement;
            Assert.Equal("v1.2.3", root.GetProperty("tag").GetString());
            Assert.Equal("deadbeefcafe", root.GetProperty("commit").GetString());
            Assert.Matches(
                @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$",
                root.GetProperty("generated_at").GetString()!);

            var images = root.GetProperty("images").EnumerateArray().ToArray();
            Assert.Equal(4, images.Length);
            Assert.Equal(
                new[] { "web", "mcp", "rag", "dbadmin" },
                images.Select(image => image.GetProperty("name").GetString()).ToArray());

            foreach (var image in images)
            {
                var name = image.GetProperty("name").GetString()!;
                Assert.Equal($"rma-scan-{name}:local", image.GetProperty("image").GetString());
                Assert.Matches(@"^sha256:[0-9a-f]{64}$", image.GetProperty("id").GetString()!);
                Assert.Equal("deadbeefcafe", image.GetProperty("revision").GetString());
                Assert.Equal($"{name}.cdx.json", image.GetProperty("sbom").GetString());
                Assert.Equal(
                    Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sboms[name]))).ToLowerInvariant(),
                    image.GetProperty("sbom_sha256").GetString());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_refuses_a_missing_sbom_and_an_unsafe_tag()
    {
        var directory = Directory.CreateTempSubdirectory("rma-release-manifest-bad-");

        try
        {
            var sbomDir = Path.Combine(directory.FullName, "sbom");
            Directory.CreateDirectory(sbomDir);
            File.WriteAllText(Path.Combine(sbomDir, "web.cdx.json"), "{}\n");
            var docker = FakeDocker(directory.FullName);
            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = docker.Replace('\\', '/'),
                ["SBOM_DIR"] = sbomDir.Replace('\\', '/'),
                ["MANIFEST_PATH"] = Path.Combine(directory.FullName, "manifest.json").Replace('\\', '/'),
                ["GIT_REVISION"] = "deadbeefcafe",
            };

            var (missingExit, _, missingError) = TestRepo.RunScript("scripts/release-manifest.sh", ["v1.2.3"], env);
            Assert.Equal(1, missingExit);
            Assert.Contains("missing SBOM", missingError, StringComparison.Ordinal);

            var (tagExit, _, tagError) = TestRepo.RunScript("scripts/release-manifest.sh", ["../v1.2.3"], env);
            Assert.Equal(2, tagExit);
            Assert.Contains("not a safe release tag", tagError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_refuses_an_image_with_a_different_revision_label()
    {
        var directory = Directory.CreateTempSubdirectory("rma-release-manifest-revision-");

        try
        {
            var sbomDir = Path.Combine(directory.FullName, "sbom");
            Directory.CreateDirectory(sbomDir);
            File.WriteAllText(Path.Combine(sbomDir, "web.cdx.json"), "{}\n");
            var docker = FakeDocker(directory.FullName);
            var env = new Dictionary<string, string>
            {
                ["DOCKER"] = docker.Replace('\\', '/'),
                ["SBOM_DIR"] = sbomDir.Replace('\\', '/'),
                ["MANIFEST_PATH"] = Path.Combine(directory.FullName, "manifest.json").Replace('\\', '/'),
                ["GIT_REVISION"] = "deadbeefcafe",
                ["FAKE_IMAGE_REVISION"] = "someothercommit",
            };

            var (exit, _, error) = TestRepo.RunScript("scripts/release-manifest.sh", ["v1.2.3"], env);

            Assert.Equal(1, exit);
            Assert.Contains("revision label 'someothercommit'", error, StringComparison.Ordinal);
            Assert.Contains("does not match 'deadbeefcafe'", error, StringComparison.Ordinal);
            Assert.False(File.Exists(env["MANIFEST_PATH"]), "a manifest was written for a mismatched image.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_registry_push_signs_pushed_digests_only_when_asked()
    {
        var directory = Directory.CreateTempSubdirectory("rma-push-sign-");

        try
        {
            var docker = FakeDocker(directory.FullName);
            var key = Path.Combine(directory.FullName, "cosign.key");
            File.WriteAllText(key, "not-a-real-key\n");
            var baseEnv = new Dictionary<string, string>
            {
                ["REGISTRY_HOST"] = "registry.rma-internal.net",
                ["REGISTRY_USER"] = "deploy",
                ["REGISTRY_TOKEN"] = "super-secret-registry-token",
                ["GIT_REVISION"] = "deadbeef",
                ["DOCKER"] = docker.Replace('\\', '/'),
                ["RMA_SIGN_IMAGES"] = "0",
            };

            var (plainExit, plainOutput, plainError) = TestRepo.RunScript("scripts/push-images.sh", ["--dry-run"], baseEnv);
            Assert.Equal(0, plainExit);
            Assert.Equal(string.Empty, plainError);
            Assert.DoesNotContain("cosign", plainOutput, StringComparison.Ordinal);

            var signedEnv = new Dictionary<string, string>(baseEnv)
            {
                ["RMA_SIGN_IMAGES"] = "1",
                ["COSIGN_KEY_FILE"] = key.Replace('\\', '/'),
            };
            var (dryExit, dryOutput, dryError) = TestRepo.RunScript("scripts/push-images.sh", ["--dry-run"], signedEnv);
            Assert.Equal(0, dryExit);
            Assert.Equal(string.Empty, dryError);
            Assert.Contains("cosign sign --yes --key", dryOutput, StringComparison.Ordinal);
            Assert.Contains(
                "registry.rma-internal.net/aienabledrma/rma-web:deadbeef@sha256:<image-digest>",
                dryOutput,
                StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-registry-token", dryOutput, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_registry_push_signs_each_pushed_digest_and_refuses_a_missing_tool_or_key()
    {
        var directory = Directory.CreateTempSubdirectory("rma-push-sign-real-");

        try
        {
            var dockerLog = Path.Combine(directory.FullName, "docker.log");
            var docker = FakeDocker(directory.FullName, dockerLog);
            var cosignLog = Path.Combine(directory.FullName, "cosign.log");
            var cosign = Path.Combine(directory.FullName, "cosign");
            File.WriteAllText(
                cosign,
                "#!/usr/bin/env bash\nprintf '%s\\n' \"$*\" >> \"$COSIGN_LOG\"\nexit 0\n");
            TestRepo.MakeExecutable(cosign);
            var key = Path.Combine(directory.FullName, "cosign.key");
            File.WriteAllText(key, "not-a-real-key\n");

            var env = new Dictionary<string, string>
            {
                ["REGISTRY_HOST"] = "registry.rma-internal.net",
                ["REGISTRY_USER"] = "deploy",
                ["REGISTRY_TOKEN"] = "super-secret-registry-token",
                ["GIT_REVISION"] = "deadbeef",
                ["DOCKER"] = docker.Replace('\\', '/'),
                ["RMA_SIGN_IMAGES"] = "1",
                ["COSIGN_KEY_FILE"] = key.Replace('\\', '/'),
                ["COSIGN"] = cosign.Replace('\\', '/'),
                ["DOCKER_LOG"] = dockerLog.Replace('\\', '/'),
                ["COSIGN_LOG"] = cosignLog.Replace('\\', '/'),
            };

            var (exit, output, error) = TestRepo.RunScript("scripts/push-images.sh", [], env);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.DoesNotContain("super-secret-registry-token", output, StringComparison.Ordinal);
            var signed = File.ReadAllLines(cosignLog);
            Assert.Equal(4, signed.Length);
            foreach (var image in new[] { "rma-web", "rma-mcp", "rma-rag", "rma-dbadmin" })
            {
                Assert.True(
                    signed.Any(line => line.StartsWith("sign --yes --key ", StringComparison.Ordinal)
                        && line.Contains($"registry.rma-internal.net/aienabledrma/{image}@sha256:", StringComparison.Ordinal)),
                    $"cosign did not sign {image}.");
            }

            // A missing key or cosign binary is a refusal before docker logs in or pushes anything.
            var missingKey = new Dictionary<string, string>(env)
            {
                ["COSIGN_KEY_FILE"] = Path.Combine(directory.FullName, "no-such.key").Replace('\\', '/'),
            };
            var (keyExit, _, keyError) = TestRepo.RunScript("scripts/push-images.sh", [], missingKey);
            Assert.Equal(2, keyExit);
            Assert.Contains("COSIGN_KEY_FILE does not exist", keyError, StringComparison.Ordinal);

            var missingCosign = new Dictionary<string, string>(env)
            {
                ["COSIGN"] = "cosign-not-installed-here",
            };
            var (cosignExit, _, cosignError) = TestRepo.RunScript("scripts/push-images.sh", [], missingCosign);
            Assert.Equal(2, cosignExit);
            Assert.Contains("is required when RMA_SIGN_IMAGES=1", cosignError, StringComparison.Ordinal);

            var noKeyName = new Dictionary<string, string>(env);
            noKeyName.Remove("COSIGN_KEY_FILE");
            var (noKeyExit, _, noKeyError) = TestRepo.RunScript("scripts/push-images.sh", ["--dry-run"], noKeyName);
            Assert.Equal(2, noKeyExit);
            Assert.Contains("needs COSIGN_KEY_FILE", noKeyError, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_workflow_attaches_the_manifest_and_sboms_to_a_release_tag()
    {
        var workflow = TestRepo.RepositoryText(".github", "workflows", "release-evidence.yml")
            .ReplaceLineEndings("\n");

        // Only a release tag or a manual run: a pull request must not create or change a release.
        Assert.Contains("tags:", workflow, StringComparison.Ordinal);
        Assert.Contains("- \"v*\"", workflow, StringComparison.Ordinal);
        Assert.Contains("workflow_dispatch:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request:", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("secrets.", workflow, StringComparison.Ordinal);

        Assert.Contains("contents: write", workflow, StringComparison.Ordinal);
        Assert.Contains("timeout-minutes:", workflow, StringComparison.Ordinal);
        Assert.Contains("KEEP_IMAGES: \"1\"", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/verify-image-scan.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/release-manifest.sh \"$TAG\"", workflow, StringComparison.Ordinal);
        Assert.Contains("GH_TOKEN: ${{ github.token }}", workflow, StringComparison.Ordinal);
        Assert.Contains("refs/tags/{0}", workflow, StringComparison.Ordinal);
        Assert.Contains("name: Check the release tag", workflow, StringComparison.Ordinal);
        Assert.Contains("refs/tags/${TAG}^{commit}", workflow, StringComparison.Ordinal);
        Assert.Contains("gh release view \"$TAG\"", workflow, StringComparison.Ordinal);
        Assert.Contains("gh release create \"$TAG\" --verify-tag", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "gh release upload \"$TAG\" artifacts/release-manifest.json artifacts/sbom/*.cdx.json --clobber",
            workflow,
            StringComparison.Ordinal);

        foreach (Match match in Regex.Matches(workflow, @"uses:\s*(\S+)"))
        {
            var use = match.Groups[1].Value;
            Assert.Matches(@"^[^@]+@[0-9a-f]{40}$", use);
        }
    }

    private static string FakeDocker(string directory, string? logPath = null)
    {
        var path = Path.Combine(directory, "docker");
        var log = (logPath ?? Path.Combine(directory, "docker.log")).Replace('\\', '/');
        var script = $$"""
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "{{log}}"
            if [ "$1" = "login" ]; then
                cat >/dev/null
                exit 0
            fi
            if [ "$1" = "image" ] && [ "$2" = "inspect" ]; then
                image="${@: -1}"
                case "$image" in
                    *web*) id="sha256:1111111111111111111111111111111111111111111111111111111111111111" ;;
                    *mcp*) id="sha256:2222222222222222222222222222222222222222222222222222222222222222" ;;
                    *rag*) id="sha256:3333333333333333333333333333333333333333333333333333333333333333" ;;
                    *dbadmin*) id="sha256:4444444444444444444444444444444444444444444444444444444444444444" ;;
                    *) echo "unexpected image $image" >&2; exit 1 ;;
                esac
                case "$4" in
                    *Id*) printf '%s\n' "$id" ;;
                    *RepoDigests*) printf '%s@sha256:%064d\n' "${image%:*}" 0 ;;
                    *) printf '%s\n' "${FAKE_IMAGE_REVISION:-$GIT_REVISION}" ;;
                esac
                exit 0
            fi
            exit 0
            """;
        File.WriteAllText(path, script.ReplaceLineEndings("\n") + "\n");
        TestRepo.MakeExecutable(path);
        return path;
    }
}
