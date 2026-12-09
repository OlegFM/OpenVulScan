namespace OpenVulScan;

/// <summary>Thrown when <c>.openvulscan.json</c> is malformed or invalid.</summary>
public sealed class ConfigException : Exception
{
    public ConfigException()
    {
    }

    public ConfigException(string message)
        : base(message)
    {
    }

    public ConfigException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
