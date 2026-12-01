using AIEnabledRma.Domain.Rma;
using AIEnabledRma.Mcp.Tools;

namespace AIEnabledRma.Tests;

/// <summary>
/// The device tools answer one question that changes with the calendar: is this unit in warranty.
/// The wizard reads that date through <see cref="IClock"/>; these tools read the wall clock, so the
/// two hosts could report different states for the same unit on the same day, and the demo's fixed
/// date moved one of them and not the other.
/// </summary>
/// <remarks>
/// The fake repository ignores the date it is given, which is why the assertion is on the date it was
/// asked about rather than on a warranty answer: a fake that recomputed warranty would agree with
/// whatever the tool passed it, so the test could not tell the injected clock from the system one.
/// </remarks>
public sealed class McpDeviceToolTests
{
    private static readonly DateTimeOffset Now = new(2030, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_warranty_date_comes_from_the_injected_clock()
    {
        var devices = new FakeDeviceRepository();
        var tools = new DeviceLookupTools(devices, new FakeRmaRepository(), new FakeClock(Now));

        await tools.FindDeviceAsync("AX-1", cancellationToken: TestContext.Current.CancellationToken);

        // Not the wall clock: the injected date is years ahead of it, so an answer computed from
        // DateTime.UtcNow cannot coincide with this one.
        Assert.Equal(new DateOnly(2030, 1, 15), Assert.Single(devices.LookupDates));
    }
}
