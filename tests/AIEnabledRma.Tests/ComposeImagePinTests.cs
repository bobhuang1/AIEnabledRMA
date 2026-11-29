using System.Text.RegularExpressions;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan S12: the identity provider the auth gate runs against is pinned by digest, like the
/// production pack's images, so a moved tag cannot change what the gate tests.
/// </summary>
public sealed class ComposeImagePinTests
{
    [Fact]
    public void The_development_keycloak_image_is_pinned_by_digest()
    {
        var compose = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker-compose.yml"));

        var image = Regex.Match(compose, @"^\s*image:\s*(quay\.io/keycloak/keycloak\S*)\s*$", RegexOptions.Multiline);

        Assert.True(image.Success, "docker-compose.yml no longer names the Keycloak image");
        Assert.Matches(@"@sha256:[0-9a-f]{64}$", image.Groups[1].Value);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null
               && !(Directory.Exists(Path.Combine(directory.FullName, "knowledge-base"))
                    && File.Exists(Path.Combine(directory.FullName, "AIEnabledRma.slnx"))))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory!.FullName;
    }
}
