using System.Reflection;

namespace AIEnabledRma.Rag;

/// <summary>
/// The commit this host was built from, as the build recorded it.
/// </summary>
/// <remarks>
/// <para>
/// The image label and this value are written from one build argument, so a container that logs
/// <c>unknown</c> and an image labelled <c>unknown</c> are the same answer to the same question:
/// who built this? Neither is worked out at runtime, because the only tree a process can see at
/// startup is the one inside the image, and that has no history in it.
/// </para>
/// <para>
/// The suite builds without the argument and therefore reads <c>unknown</c>: the value a deployment
/// replaces, and the one scripts/verify-images.sh asserts the pack does.
/// </para>
/// </remarks>
public static class BuildRevision
{
    /// <summary>
    /// What a build that was given no revision says. Never an empty string: a log line with nothing
    /// after it reads like a formatting fault rather than an answer.
    /// </summary>
    public const string Unknown = "unknown";

    /// <summary>This assembly's revision.</summary>
    public static string Value { get; } = From(typeof(BuildRevision).Assembly);

    /// <summary>
    /// The revision recorded in <paramref name="assembly"/>, or <see cref="Unknown"/> when the build
    /// recorded none.
    /// </summary>
    public static string From(Assembly assembly) =>
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == "GitRevision")?.Value is { Length: > 0 } revision
                ? revision
                : Unknown;
}
