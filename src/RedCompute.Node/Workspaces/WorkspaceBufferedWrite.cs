using RedCompute.NodeLink.Workspaces;

namespace RedCompute.Node.Workspaces;

/// <summary>One open handle's replacement bytes and conditional server revision.</summary>
internal sealed class WorkspaceBufferedWrite(
    WorkspaceCommitter committer, WorkspaceProjectionRequest operation, byte[] initialContent)
{
    private WorkspaceProjectionRequest _operation = operation;
    private bool _dirty;
    private WorkspaceCommitOutcome? _failure;

    internal byte[] Content { get; private set; } = initialContent;
    internal Guid OperationId => _operation.OperationId!.Value;
    internal uint Revision => _operation.BaseRevision!.Value;
    internal string TargetPath => _operation.Path;

    internal void DiscardUnsent()
    {
        if (_dirty && _failure is null)
            committer.DiscardUnsent(_operation, Content);
    }

    internal bool Replace(byte[] content)
    {
        if (_failure is not null) return false;
        try
        {
            committer.Stage(_operation with { Length = content.Length }, content, replaceUnsent: _dirty);
            Content = content;
            _dirty = true;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    internal async Task<WorkspaceCommitOutcome> FlushAsync(CancellationToken ct)
    {
        if (_failure is not null) return _failure;
        if (!_dirty) return new(200, null, Revision);

        var result = await committer.CommitAsync(_operation with { Length = Content.Length }, Content, ct).ConfigureAwait(false);
        if (!result.Committed)
        {
            _failure = result;
            return result;
        }

        _dirty = false;
        _operation = _operation with
        {
            Operation = WorkspaceProjectionOperation.Commit,
            OperationId = Guid.NewGuid(),
            BaseRevision = result.Revision,
            ParentId = null,
        };
        return result;
    }
}
