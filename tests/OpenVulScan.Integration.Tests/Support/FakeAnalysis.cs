namespace OpenVulScan.Tests;

/// <summary>
/// A gate analysis without MSBuild: plays <c>attempts</c> in order (the last one repeats), counts the calls and keeps
/// the requests.
/// </summary>
internal sealed class FakeAnalysis(params Func<AnalysisResult>[] attempts)
{
    private readonly List<AnalysisRequest> _requests = [];

    public int Calls => _requests.Count;

    public IReadOnlyList<AnalysisRequest> Requests => _requests;

    public Task<AnalysisResult> RunAsync(AnalysisRequest request, CancellationToken ct)
    {
        _requests.Add(request);
        return Task.FromResult(attempts[Math.Min(_requests.Count - 1, attempts.Length - 1)]());
    }
}
