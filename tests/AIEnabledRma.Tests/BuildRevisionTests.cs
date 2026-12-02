using System.Reflection;
using AIEnabledRma.Domain;

namespace AIEnabledRma.Tests;

/// <summary>
/// The revision each host reports at startup, read from the assembly the build wrote it into.
/// </summary>
/// <remarks>
/// The value itself comes from the image build - scripts/verify-images.sh reads it back from the
/// image label and from each running host's log - so what is asserted here is the contract around
/// it: every host declares the attribute, the helper reads the assembly it is pointed at, the value
/// the running process reports is its own assembly's, and an assembly without one says
/// <c>unknown</c> rather than logging a bare label with nothing after it.
/// </remarks>
public sealed class BuildRevisionTests
{
    public static TheoryData<string> Hosts =>
        new() { "AIEnabledRma.Web", "AIEnabledRma.Mcp", "AIEnabledRma.Rag" };

    [Theory]
    [MemberData(nameof(Hosts))]
    public void Each_host_assembly_records_the_revision_its_build_was_given(string name)
    {
        // A host that stops declaring the metadata would still log something, so the attribute is
        // asserted before the value: `unknown` in every log is a build nobody told, which is the
        // state this half exists to keep visible.
        var assembly = Assembly.Load(name);
        var recorded = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == "GitRevision");

        Assert.NotNull(recorded);
        Assert.Equal(recorded!.Value, BuildRevision.From(assembly));
        Assert.False(string.IsNullOrWhiteSpace(BuildRevision.From(assembly)));
    }

    [Fact]
    public void An_assembly_with_no_recorded_revision_says_unknown() =>
        // The test assembly carries no GitRevision: the shape of a build whose argument was never
        // passed, which must still answer rather than leaving the log line blank.
        Assert.Equal(BuildRevision.Unknown, BuildRevision.From(typeof(BuildRevisionTests).Assembly));

    [Fact]
    public void The_value_is_the_running_host_s_revision()
    {
        // The helper lives in Domain, which carries no revision and is linked into every host: the
        // value has to be the running process's own assembly, or all three hosts would report the
        // same library's answer.
        var entry = Assembly.GetEntryAssembly();

        Assert.NotNull(entry);
        Assert.Equal(BuildRevision.From(entry!), BuildRevision.Value);
    }
}
