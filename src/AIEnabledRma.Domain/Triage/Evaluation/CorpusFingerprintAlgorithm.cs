namespace AIEnabledRma.Domain.Triage.Evaluation;

/// <summary>
/// Which algorithm produced a recorded corpus fingerprint, so two entries are compared only when they
/// were measured on the same one.
/// </summary>
/// <remarks>
/// The definition changed on 2026-12-08. Version 1 hashed every <c>*.md</c> under the corpus root, the
/// directory README included. Version 2 hashes the articles only, because the loader and
/// <c>scripts/corpus-review.sh</c> both skip that README. The same articles therefore produce two
/// different strings, so an entry taken under one version cannot be called equal or different to a
/// hash taken under the other: the pair would be answering a question about the algorithm rather than
/// about the corpus.
/// </remarks>
public static class CorpusFingerprintAlgorithm
{
    /// <summary>The corpus directory's README was hashed as if it were an article.</summary>
    public const int ReadmeIncluded = 1;

    /// <summary>Only articles are hashed; the README is documentation, not content.</summary>
    public const int Current = 2;

    /// <summary>
    /// Null when an entry measured under <paramref name="recorded"/> is comparable with this tree,
    /// otherwise the sentence to show the person who has to fix it.
    /// </summary>
    public static string? Problem(int? recorded)
    {
        if (recorded == Current)
        {
            return null;
        }

        if (recorded is null)
        {
            return "records no corpusFingerprintVersion, so the fingerprint beside it cannot be compared with "
                + $"this tree's, which is version {Current}: the same articles hash to different values depending "
                + "on which files the algorithm covered. Append an entry that records the version.";
        }

        return $"was measured under corpus fingerprint version {recorded}, and this tree takes version {Current}. "
            + (recorded == ReadmeIncluded
                ? "Version 1 hashed the corpus directory's README like an article and version 2 does not, so the "
                  + "two hashes describe different inputs. Only a measurement taken now is comparable with this "
                  + "corpus, so append one instead of editing this entry."
                : "The algorithm changed, so the two hashes describe different inputs. Only a measurement taken "
                  + "now is comparable with this corpus, so append one instead of editing this entry.");
    }
}
