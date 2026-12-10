using RedCompute.Core.Sessions;

namespace RedCompute.PluginSdk;

/// <summary>A call-owned completion runtime. The caller supplies the current context on each turn.</summary>
public interface IReusableToolFreeCompletion : IAsyncDisposable
{
    Task<SessionGenerateResult> GenerateAsync(SessionGenerateRequest request, CancellationToken ct);
}

public interface IReusableToolFreeCompletionProvider
{
    Task<IReusableToolFreeCompletion?> OpenToolFreeCompletionAsync(string model, CancellationToken ct);
}
