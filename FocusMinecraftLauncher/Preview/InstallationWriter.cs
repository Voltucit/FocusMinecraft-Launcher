namespace FocusMinecraftLauncher.Preview;

/// <summary>同一游戏目录仍只允许一个写入者。队列和属性通知在会话的 UI 线程上维护。</summary>
internal sealed class InstallationWriter
{
    private sealed record Waiter(PreviewTask Task, TaskCompletionSource Ready);
    private readonly List<Waiter> _queue = [];
    private bool _held;

    internal async Task WaitAsync(PreviewTask task, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!_held)
        {
            _held = true;
            return;
        }

        var waiter = new Waiter(task, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _queue.Add(waiter);
        UpdatePositions();
        // 取消和交接竞争同一个完成源。交接成功后由调用方的 finally 释放目录。
        using var registration = token.Register(() => waiter.Ready.TrySetCanceled(token));
        try { await waiter.Ready.Task; }
        finally
        {
            if (_queue.Remove(waiter)) UpdatePositions();
            task.SetQueuePosition(0, 0);
        }
        // 交接已成功，但 UI 恢复执行前用户又点了暂停或取消。
        if (token.IsCancellationRequested)
        {
            Release();
            token.ThrowIfCancellationRequested();
        }
    }

    internal void Move(PreviewTask task, int delta)
    {
        var index = _queue.FindIndex(item => item.Task == task);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= _queue.Count) return;
        (_queue[index], _queue[target]) = (_queue[target], _queue[index]);
        UpdatePositions();
    }

    internal void Release()
    {
        while (_queue.Count > 0)
        {
            var next = _queue[0];
            _queue.RemoveAt(0);
            if (!next.Ready.TrySetResult()) continue;
            UpdatePositions();
            return;
        }
        _held = false;
    }

    private void UpdatePositions()
    {
        for (var index = 0; index < _queue.Count; index++)
            _queue[index].Task.SetQueuePosition(index + 1, _queue.Count);
    }
}
