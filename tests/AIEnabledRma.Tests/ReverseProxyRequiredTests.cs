using System.Text.RegularExpressions;
using AIEnabledRma.Web;

namespace AIEnabledRma.Tests;

/// <summary>
/// Plan S1: behind the production proxy every visitor arrives from the proxy's address, so a
/// deployment that is only reached through a proxy must name it, or the wizard's rate limit keys
/// every customer on one shared partition.
/// </summary>
public sealed class ReverseProxyRequiredTests
{
    [Fact]
    public void Production_refuses_a_required_proxy_that_is_not_named()
    {
        var options = new TrustedProxyOptions { Required = true };

        var thrown = Assert.Throws<InvalidOperationException>(() => options.EnsureStartupAllowed(isProduction: true));

        Assert.Contains("ReverseProxy:TrustedProxies", thrown.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, true, false)]
    public void Any_other_combination_starts(bool required, bool named, bool production)
    {
        var options = new TrustedProxyOptions
        {
            Required = required,
            TrustedProxies = named ? ["172.30.0.2"] : [],
        };

        options.EnsureStartupAllowed(production);
    }

    [Fact]
    public void The_production_pack_trusts_exactly_the_proxys_fixed_address()
    {
        var pack = RepositoryFile("docker-compose.prod.yml");

        var proxyAddress = Regex.Match(pack, @"ipv4_address:\s*(?<ip>[0-9.]+)").Groups["ip"].Value;
        var trusted = Regex.Match(pack, @"ReverseProxy__TrustedProxies__0:\s*(?<ip>[0-9.]+)").Groups["ip"].Value;

        Assert.NotEqual(string.Empty, proxyAddress);
        Assert.Equal(proxyAddress, trusted);
        Assert.Matches(@"ReverseProxy__Required:\s*""true""", pack);
        Assert.Matches(@"subnet:\s*172\.30\.0\.0/24", pack);

        // The static address sits inside a subnet Docker also hands out dynamically, and the pool
        // starts at the low end: a service started before the proxy takes .2, and the proxy then
        // stops the deploy with "Address already in use". The rehearsal found that; the pool has to
        // start clear of the address this pack fixes.
        var pool = Regex.Match(pack, @"ip_range:\s*(?<range>[0-9./]+)").Groups["range"].Value;

        Assert.NotEqual(string.Empty, pool);
        Assert.False(
            Contains(proxyAddress, pool),
            $"the proxy's fixed address {proxyAddress} is inside the dynamic pool {pool}");
    }

    /// <summary>Whether an IPv4 address falls inside a CIDR block, as Docker reads the two.</summary>
    private static bool Contains(string address, string cidr)
    {
        var parts = cidr.Split('/');
        var network = System.Net.IPAddress.Parse(parts[0]).GetAddressBytes();
        var candidate = System.Net.IPAddress.Parse(address).GetAddressBytes();
        var bits = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);

        for (var i = 0; i < bits; i++)
        {
            var mask = (byte)(0x80 >> (i % 8));
            if ((network[i / 8] & mask) != (candidate[i / 8] & mask))
            {
                return false;
            }
        }

        return true;
    }

    private static string RepositoryFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }
        }

        throw new FileNotFoundException($"Could not find {relativePath} above the test output.");
    }
}
