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
                    ["GITHUB_ACTIONS"] = "true",
                    ["GITHUB_REPOSITORY"] = "owner/repo",
                    ["GITHUB_SERVER_URL"] = "https://github.com",
                    ["GITHUB_RUN_ID"] = "42",
                    ["GITHUB_RUN_ATTEMPT"] = "2",
                    ["GITHUB_EVENT_NAME"] = "push",
                    ["GITHUB_REF"] = "refs/tags/v1.2.3",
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

            var provenance = root.GetProperty("provenance");
            Assert.Equal("github-actions", provenance.GetProperty("builder").GetString());
            Assert.Equal("owner/repo", provenance.GetProperty("repository").GetString());
            Assert.Equal("42", provenance.GetProperty("workflow_run_id").GetString());
            Assert.Equal("2", provenance.GetProperty("workflow_run_attempt").GetString());
            Assert.Equal(
                "https://github.com/owner/repo/actions/runs/42",
                provenance.GetProperty("workflow_run_url").GetString());
            Assert.Equal("push", provenance.GetProperty("event").GetString());
            Assert.Equal("refs/tags/v1.2.3", provenance.GetProperty("ref").GetString());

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

        // Provenance is signed under the workflow's OIDC identity, and the attached files are
        // verified against the built images instead of trusting the upload step.
        Assert.Contains(
            "actions/attest-build-provenance@4d101475d8b20a2381f78447822ac1eab6504dd8",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("subject-path:", workflow, StringComparison.Ordinal);
        Assert.Contains("id-token: write", workflow, StringComparison.Ordinal);
        Assert.Contains("attestations: write", workflow, StringComparison.Ordinal);
        Assert.Contains(
            "REQUIRE_SIGNED_TAG: ${{ vars.REQUIRE_SIGNED_RELEASE_TAG }}",
            workflow,
            StringComparison.Ordinal);
        Assert.Contains("git tag --verify \"$TAG\"", workflow, StringComparison.Ordinal);
        Assert.Contains("scripts/sign-release-tag.sh", workflow, StringComparison.Ordinal);
        Assert.Contains("name: Verify the attached manifest against the attached SBOMs and built images", workflow, StringComparison.Ordinal);
        Assert.Contains("gh release download \"$TAG\"", workflow, StringComparison.Ordinal);
        Assert.Contains("./scripts/release-manifest.sh --verify \"$TAG\"", workflow, StringComparison.Ordinal);

        // The workflow checks every attestation itself with the same command a reader runs, so a
        // missing or mismatched attestation fails the run instead of waiting for an operator.
        Assert.Contains("name: Verify the attestation of the manifest and SBOMs", workflow, StringComparison.Ordinal);
        Assert.Contains("gh attestation verify \"$file\" --repo \"$GITHUB_REPOSITORY\"", workflow, StringComparison.Ordinal);
        Assert.Contains("for file in \"$dir/release-manifest.json\" \"$dir\"/*.cdx.json; do", workflow, StringComparison.Ordinal);

        // A manual dry run writes, attests and verifies the files on disk and never touches a release.
        Assert.Contains("dry_run:", workflow, StringComparison.Ordinal);
        Assert.Contains("type: boolean", workflow, StringComparison.Ordinal);
        Assert.Contains("if: ${{ !inputs.dry_run }}", workflow, StringComparison.Ordinal);
        Assert.Contains("if: ${{ inputs.dry_run }}", workflow, StringComparison.Ordinal);
        Assert.Contains("name: Verify the manifest and SBOMs on disk (dry run)", workflow, StringComparison.Ordinal);
        Assert.Contains("cp artifacts/release-manifest.json \"$dir/\"", workflow, StringComparison.Ordinal);

        // A manual run checks out the tag, but github.ref stays the dispatched branch, so the
        // write step pins the tag ref the manifest verify step requires.
        var writeStep = StepBlock(workflow, "Write the release manifest");
        Assert.Contains(
            "GITHUB_REF: refs/tags/${{ github.event.inputs.tag || github.ref_name }}",
            writeStep,
            StringComparison.Ordinal);

        // The two release steps are the only ones that create, upload or download the release, and
        // both carry the dry-run guard. The attestation and dry-run verify steps stay unconditional.
        var attachStep = StepBlock(workflow, "Attach the manifest and SBOMs to the GitHub Release");
        Assert.Contains("if: ${{ !inputs.dry_run }}", attachStep, StringComparison.Ordinal);
        Assert.Contains("gh release create", attachStep, StringComparison.Ordinal);
        Assert.Contains("gh release upload", attachStep, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(workflow, "gh release create").OfType<Match>());
        Assert.Single(Regex.Matches(workflow, "gh release upload").OfType<Match>());

        var attachedVerifyStep = StepBlock(
            workflow,
            "Verify the attached manifest against the attached SBOMs and built images");
        Assert.Contains("if: ${{ !inputs.dry_run }}", attachedVerifyStep, StringComparison.Ordinal);
        Assert.Contains("gh release download", attachedVerifyStep, StringComparison.Ordinal);

        var diskVerifyStep = StepBlock(workflow, "Verify the manifest and SBOMs on disk (dry run)");
        Assert.Contains("if: ${{ inputs.dry_run }}", diskVerifyStep, StringComparison.Ordinal);
        Assert.DoesNotContain("gh release", diskVerifyStep, StringComparison.Ordinal);

        var attestationStep = StepBlock(workflow, "Verify the attestation of the manifest and SBOMs");
        Assert.DoesNotContain("\n        if:", attestationStep, StringComparison.Ordinal);
        Assert.Contains("gh attestation verify", attestationStep, StringComparison.Ordinal);

        foreach (Match match in Regex.Matches(workflow, @"uses:\s*(\S+)"))
        {
            var use = match.Groups[1].Value;
            Assert.Matches(@"^[^@]+@[0-9a-f]{40}$", use);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_missing_or_mismatched_provenance()
    {
        var fixture = WriteManifest("rma-release-verify-provenance-");

        try
        {
            var manifest = File.ReadAllText(fixture.Manifest);

            // A manifest that names only the tag, commit and images is refused: the provenance
            // block is what ties the evidence to the run that produced it.
            using (var json = JsonDocument.Parse(manifest))
            {
                var stripped = System.Text.Json.Nodes.JsonNode.Parse(manifest)!.AsObject();
                Assert.True(stripped.Remove("provenance"), "the fixture manifest has no provenance block to remove.");
                File.WriteAllText(fixture.Manifest, stripped.ToJsonString());
            }

            var (missingExit, _, missingError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, missingExit);
            Assert.Contains("manifest has no provenance block", missingError, StringComparison.Ordinal);

            // A manifest from another repository is refused when the check runs in a repository.
            var otherRepo = manifest.Replace(
                "\"repository\" : \"owner/repo\"",
                "\"repository\" : \"other/repo\"",
                StringComparison.Ordinal);
            Assert.NotEqual(manifest, otherRepo);
            File.WriteAllText(fixture.Manifest, otherRepo);
            var (repoExit, _, repoError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, repoExit);
            Assert.Contains("provenance repository 'other/repo' does not match 'owner/repo'", repoError, StringComparison.Ordinal);

            // The run URL must name the repository and the recorded run id, not another run.
            var otherRun = manifest.Replace(
                "/actions/runs/42",
                "/actions/runs/77",
                StringComparison.Ordinal);
            Assert.NotEqual(manifest, otherRun);
            File.WriteAllText(fixture.Manifest, otherRun);
            var (runExit, _, runError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, runExit);
            Assert.Contains("workflow_run_url", runError, StringComparison.Ordinal);
            Assert.Contains("does not match", runError, StringComparison.Ordinal);

            // An unknown builder is refused even when every other field looks right.
            var badBuilder = manifest.Replace(
                "\"builder\" : \"github-actions\"",
                "\"builder\" : \"someone-else\"",
                StringComparison.Ordinal);
            Assert.NotEqual(manifest, badBuilder);
            File.WriteAllText(fixture.Manifest, badBuilder);
            var (builderExit, _, builderError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, builderExit);
            Assert.Contains("builder 'someone-else'", builderError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_loose_provenance_and_a_foreign_image_reference()
    {
        var fixture = WriteManifest("rma-release-verify-loose-");

        try
        {
            var manifest = File.ReadAllText(fixture.Manifest);

            void Refuses(string changedManifest, string expectedError)
            {
                Assert.NotEqual(manifest, changedManifest);
                File.WriteAllText(fixture.Manifest, changedManifest);
                var (exit, _, error) = TestRepo.RunScript(
                    "scripts/release-manifest.sh",
                    ["--verify", "v1.2.3"],
                    fixture.Env);
                Assert.Equal(1, exit);
                Assert.Contains(expectedError, error, StringComparison.Ordinal);
            }

            // An image reference other than the local rma-scan-<name>:local build.
            Refuses(
                manifest.Replace(
                    "\"image\" : \"rma-scan-web:local\"",
                    "\"image\" : \"evil:latest\"",
                    StringComparison.Ordinal),
                "manifest image 'web' names 'evil:latest'");

            // An image id that is not a sha256 digest.
            Refuses(
                manifest.Replace(
                    "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                    "sha256:not-a-digest",
                    StringComparison.Ordinal),
                "manifest image 'web' id is not a sha256 digest");

            // An SBOM hash that is not 64 lowercase hex characters.
            var webHash = Regex.Match(
                manifest,
                "\"sbom_sha256\" : \"([0-9a-f]{64})\"");
            Assert.True(webHash.Success, "the fixture has no SBOM hash.");
            Refuses(
                manifest.Replace(
                    webHash.Value,
                    "\"sbom_sha256\" : \"ABC\"",
                    StringComparison.Ordinal),
                "manifest image 'web' sbom_sha256 is not a SHA-256 hex digest");

            // A non-push event on a release evidence manifest.
            Refuses(
                manifest.Replace(
                    "\"event\" : \"push\"",
                    "\"event\" : \"pull_request\"",
                    StringComparison.Ordinal),
                "manifest provenance event 'pull_request' is not push or workflow_dispatch");

            // A branch ref instead of the release tag ref.
            Refuses(
                manifest.Replace(
                    "\"ref\" : \"refs/tags/v1.2.3\"",
                    "\"ref\" : \"refs/heads/main\"",
                    StringComparison.Ordinal),
                "manifest provenance ref 'refs/heads/main' does not match 'refs/tags/v1.2.3'");

            // A run id that is not numeric, even though the URL still matches it.
            var badRunId = manifest.Replace(
                "\"workflow_run_id\" : \"42\"",
                "\"workflow_run_id\" : \"42/attempts/1\"",
                StringComparison.Ordinal);
            badRunId = badRunId.Replace(
                "/actions/runs/42\"",
                "/actions/runs/42/attempts/1\"",
                StringComparison.Ordinal);
            Refuses(badRunId, "manifest provenance workflow_run_id '42/attempts/1' is not a run id");

            // A run attempt that is not numeric.
            Refuses(
                manifest.Replace(
                    "\"workflow_run_attempt\" : \"2\"",
                    "\"workflow_run_attempt\" : \"x\"",
                    StringComparison.Ordinal),
                "manifest provenance workflow_run_attempt 'x' is not a run attempt");
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_accepts_a_local_manifest_with_empty_run_fields()
    {
        var directory = Directory.CreateTempSubdirectory("rma-release-verify-local-");

        try
        {
            var root = directory.FullName;
            var sbomDir = Path.Combine(root, "sbom");
            Directory.CreateDirectory(sbomDir);
            foreach (var name in new[] { "web", "mcp", "rag", "dbadmin" })
            {
                File.WriteAllText(
                    Path.Combine(sbomDir, $"{name}.cdx.json"),
                    "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"" + name + "\"}}}\n");
            }

            var docker = FakeDocker(root);
            var manifest = Path.Combine(root, "release-manifest.json");
            var writeEnv = new Dictionary<string, string>
            {
                ["DOCKER"] = docker.Replace('\\', '/'),
                ["SBOM_DIR"] = sbomDir.Replace('\\', '/'),
                ["MANIFEST_PATH"] = manifest.Replace('\\', '/'),
                ["GIT_REVISION"] = "deadbeefcafe",
            };

            // No GITHUB_ACTIONS: the manifest records a local build with empty run fields.
            var (writeExit, _, writeError) = TestRepo.RunScript("scripts/release-manifest.sh", ["v1.2.3"], writeEnv);
            Assert.Equal(0, writeExit);
            Assert.Equal(string.Empty, writeError);

            var verifyEnv = new Dictionary<string, string>(writeEnv)
            {
                ["GITHUB_REPOSITORY"] = "owner/repo",
            };
            var (exit, output, error) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                verifyEnv);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("release manifest verified:", output, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_accepts_a_matching_manifest_and_sboms()
    {
        var fixture = WriteManifest("rma-release-verify-");

        try
        {
            var (exit, output, error) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);

            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("release manifest verified:", output, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_a_tampered_sbom()
    {
        var fixture = WriteManifest("rma-release-verify-tamper-");

        try
        {
            File.AppendAllText(Path.Combine(fixture.SbomDir, "web.cdx.json"), "tampered\n");

            var (exit, _, error) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);

            Assert.Equal(1, exit);
            Assert.Contains("web.cdx.json SHA-256", error, StringComparison.Ordinal);
            Assert.Contains("does not match manifest", error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_a_missing_sbom()
    {
        var fixture = WriteManifest("rma-release-verify-missing-");

        try
        {
            File.Delete(Path.Combine(fixture.SbomDir, "rag.cdx.json"));

            var (exit, _, error) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);

            Assert.Equal(1, exit);
            Assert.Contains("missing SBOM", error, StringComparison.Ordinal);
            Assert.Contains("rag.cdx.json", error, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_a_wrong_tag_commit_or_manifest()
    {
        var fixture = WriteManifest("rma-release-verify-meta-");

        try
        {
            var (tagExit, _, tagError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v9.9.9"],
                fixture.Env);
            Assert.Equal(1, tagExit);
            Assert.Contains("manifest tag 'v1.2.3' does not match 'v9.9.9'", tagError, StringComparison.Ordinal);

            var wrongCommit = new Dictionary<string, string>(fixture.Env)
            {
                ["GIT_REVISION"] = "cafebabedead",
            };
            var (commitExit, _, commitError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                wrongCommit);
            Assert.Equal(1, commitExit);
            Assert.Contains("manifest commit 'deadbeefcafe'", commitError, StringComparison.Ordinal);

            File.WriteAllText(fixture.Manifest, "{not json\n");
            var (jsonExit, _, jsonError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, jsonExit);
            Assert.Contains("not a valid JSON object", jsonError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_manifest_verify_mode_refuses_a_changed_image_or_a_missing_image_entry()
    {
        var fixture = WriteManifest("rma-release-verify-image-");

        try
        {
            var manifest = File.ReadAllText(fixture.Manifest);
            var changed = manifest.Replace(
                "sha256:1111111111111111111111111111111111111111111111111111111111111111",
                "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                StringComparison.Ordinal);
            Assert.NotEqual(manifest, changed);
            File.WriteAllText(fixture.Manifest, changed);

            var (idExit, _, idError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, idExit);
            Assert.Contains("does not match manifest", idError, StringComparison.Ordinal);

            File.WriteAllText(
                fixture.Manifest,
                """{"tag":"v1.2.3","commit":"deadbeefcafe","images":[]}""");
            var (missingExit, _, missingError) = TestRepo.RunScript(
                "scripts/release-manifest.sh",
                ["--verify", "v1.2.3"],
                fixture.Env);
            Assert.Equal(1, missingExit);
            Assert.Contains("manifest is missing image 'web'", missingError, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(fixture.Directory, recursive: true);
        }
    }

    [Fact]
    public void The_release_tag_signing_script_signs_a_new_tag_with_gits_own_key()
    {
        var directory = Directory.CreateTempSubdirectory("rma-sign-tag-");

        try
        {
            var log = Path.Combine(directory.FullName, "git.log");
            var git = FakeGit(directory.FullName, log);
            var env = new Dictionary<string, string>
            {
                ["GIT"] = git.Replace('\\', '/'),
            };

            var (exit, output, error) = TestRepo.RunScript(
                "scripts/sign-release-tag.sh",
                ["v1.2.3", "deadbeefcafe"],
                env);
            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, error);
            Assert.Contains("signed release tag v1.2.3", output, StringComparison.Ordinal);
            var calls = File.ReadAllLines(log);
            Assert.Contains(calls, call => call.Contains("tag -s v1.2.3", StringComparison.Ordinal)
                && call.Contains("deadbeefcafe", StringComparison.Ordinal));

            var unsafeTag = TestRepo.RunScript("scripts/sign-release-tag.sh", ["../v1.2.3"], env);
            Assert.Equal(2, unsafeTag.ExitCode);
            Assert.Contains("not a safe release tag", unsafeTag.Error, StringComparison.Ordinal);

            var existing = TestRepo.RunScript(
                "scripts/sign-release-tag.sh",
                ["v1.2.3"],
                new Dictionary<string, string>(env) { ["FAKE_TAG_EXISTS"] = "1" });
            Assert.Equal(1, existing.ExitCode);
            Assert.Contains("already exists", existing.Error, StringComparison.Ordinal);

            var missing = TestRepo.RunScript(
                "scripts/sign-release-tag.sh",
                ["v1.2.3"],
                new Dictionary<string, string>(env) { ["FAKE_COMMIT_MISSING"] = "1" });
            Assert.Equal(2, missing.ExitCode);
            Assert.Contains("cannot resolve commit", missing.Error, StringComparison.Ordinal);

            var failedSign = TestRepo.RunScript(
                "scripts/sign-release-tag.sh",
                ["v1.2.3"],
                new Dictionary<string, string>(env) { ["FAKE_SIGN_FAIL"] = "1" });
            Assert.Equal(1, failedSign.ExitCode);
            Assert.Contains("could not sign tag", failedSign.Error, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string StepBlock(string workflow, string name)
    {
        var start = workflow.IndexOf($"- name: {name}", StringComparison.Ordinal);
        Assert.True(start >= 0, $"the step '{name}' is missing.");
        var next = workflow.IndexOf("\n      - ", start + 1, StringComparison.Ordinal);

        return next < 0 ? workflow[start..] : workflow[start..next];
    }

    private static (string Directory, string SbomDir, string Manifest, Dictionary<string, string> Env) WriteManifest(
        string prefix)
    {
        var directory = Directory.CreateTempSubdirectory(prefix);
        var root = directory.FullName;
        var sbomDir = Path.Combine(root, "sbom");
        Directory.CreateDirectory(sbomDir);
        foreach (var name in new[] { "web", "mcp", "rag", "dbadmin" })
        {
            File.WriteAllText(
                Path.Combine(sbomDir, $"{name}.cdx.json"),
                "{\"bomFormat\":\"CycloneDX\",\"metadata\":{\"component\":{\"name\":\"" + name + "\"}}}\n");
        }

        var docker = FakeDocker(root);
        var manifest = Path.Combine(root, "release-manifest.json");
        var env = new Dictionary<string, string>
        {
            ["DOCKER"] = docker.Replace('\\', '/'),
            ["SBOM_DIR"] = sbomDir.Replace('\\', '/'),
            ["MANIFEST_PATH"] = manifest.Replace('\\', '/'),
            ["GIT_REVISION"] = "deadbeefcafe",
            ["GITHUB_ACTIONS"] = "true",
            ["GITHUB_REPOSITORY"] = "owner/repo",
            ["GITHUB_SERVER_URL"] = "https://github.com",
            ["GITHUB_RUN_ID"] = "42",
            ["GITHUB_RUN_ATTEMPT"] = "2",
            ["GITHUB_EVENT_NAME"] = "push",
            ["GITHUB_REF"] = "refs/tags/v1.2.3",
        };

        var (exit, _, error) = TestRepo.RunScript("scripts/release-manifest.sh", ["v1.2.3"], env);
        Assert.Equal(0, exit);
        Assert.Equal(string.Empty, error);

        return (root, sbomDir, manifest, env);
    }

    private static string FakeGit(string directory, string logPath)
    {
        var path = Path.Combine(directory, "git");
        var log = logPath.Replace('\\', '/');
        var script = $$"""
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "{{log}}"
            if [ "$1" = "rev-parse" ]; then
                last="${@: -1}"
                case "$last" in
                    *"^{commit}")
                        if [ "${FAKE_COMMIT_MISSING:-0}" = "1" ]; then exit 1; fi
                        printf '%s\n' "deadbeefcafe"
                        exit 0 ;;
                    refs/tags/*)
                        if [ "${FAKE_TAG_EXISTS:-0}" = "1" ]; then printf '%s\n' "deadbeefcafe"; exit 0; fi
                        exit 1 ;;
                esac
                exit 1
            fi
            if [ "$1" = "tag" ] && [ "$2" = "-s" ]; then
                if [ "${FAKE_SIGN_FAIL:-0}" = "1" ]; then exit 1; fi
                exit 0
            fi
            exit 1
            """;
        File.WriteAllText(path, script.ReplaceLineEndings("\n") + "\n");
        TestRepo.MakeExecutable(path);
        return path;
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
