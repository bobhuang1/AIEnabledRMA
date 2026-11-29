using System.Reflection;
using AIEnabledRma.Rag;

namespace AIEnabledRma.Tests;

/// <summary>
/// The revision the host reports at startup, read from the assembly the build wrote it into.
/// </summary>
/// <remarks>
/// The value itself comes from the image build - scripts/verify-images.sh reads it back from the
/// image label and from the running host's log - so what is asserted here is the contract around it:
/// the attribute exists, it is what the host reads, and an assembly without one says <c>unknown</c>
/// rather than logging a bare label with nothing after it.
/// </remarks>
public sealed class BuildRevisionTests
{
    [Fact]
    public void The_rag_assembly_records_the_revision_the_build_was_given()
    {
        var recorded = typeof(BuildRevision).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "GitRevision");

        Assert.NotNull(recorded);
        Assert.Equal(recorded!.Value, BuildRevision.Value);
        Assert.False(string.IsNullOrWhiteSpace(BuildRevision.Value));
    }

    [Fact]
    public void An_assembly_with_no_recorded_revision_says_unknown()
    {
        // The test assembly carries no GitRevision: the shape of a build whose argument was never
        // passed, which must still answer rather than leaving the log line blank.
        Assert.Equal(BuildRevision.Unknown, BuildRevision.From(typeof(BuildRevisionTests).Assembly));
    }
}
