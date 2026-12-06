using System.Collections.Concurrent;
using Application.DTOs.Admin;

namespace Infrastructure.Mqtt;

public sealed class PendingSelfTests
{
    private readonly ConcurrentDictionary<string, PendingTest> _pending = new(StringComparer.Ordinal);

    public Task<DiagnosticsResultDto>? TryStart(string deviceCode, string requestId)
    {
        var pending = new PendingTest(requestId, new(TaskCreationOptions.RunContinuationsAsynchronously));
        return _pending.TryAdd(deviceCode, pending) ? pending.Result.Task : null;
    }

    public void Complete(string deviceCode, string requestId, DiagnosticsResultDto result)
    {
        if (_pending.TryGetValue(deviceCode, out var pending) && pending.RequestId == requestId)
            pending.Result.TrySetResult(result);
    }

    public void Remove(string deviceCode) => _pending.TryRemove(deviceCode, out _);

    private sealed record PendingTest(string RequestId, TaskCompletionSource<DiagnosticsResultDto> Result);
}
