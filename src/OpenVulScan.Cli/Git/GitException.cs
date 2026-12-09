namespace OpenVulScan;

/// <summary>A git command failed or printed output that cannot be parsed exactly.</summary>
internal sealed class GitException : Exception
{
    public GitException()
    {
    }

    public GitException(string message)
        : base(message)
    {
    }

    public GitException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public GitException(string message, string stderr)
        : base(message)
    {
        Stderr = stderr;
    }

    /// <summary>Standard error of the failed git command; empty when not applicable.</summary>
    public string Stderr { get; } = string.Empty;
}
