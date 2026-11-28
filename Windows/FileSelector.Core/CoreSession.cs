namespace FileSelector.Core;

/// <summary>
/// 一次选择会话：封装原生引擎句柄与后台事件线程。
/// <para>生命周期：构造即开始轮询；<see cref="Dispose"/> 会唤醒并结束轮询线程、销毁引擎（内核负责取消并等待全部扫描线程）。</para>
/// <para>线程：命令方法可在任意线程调用；<see cref="Events"/> 在后台线程触发，订阅方自行切换到 UI 线程。</para>
/// </summary>
public sealed class CoreSession : IDisposable
{
    /// <summary>轮询超时：决定 Dispose 的最长等待时间下界，也决定界面刷新的最高频率。</summary>
    private const uint PollTimeoutMs = 33;

    private readonly IntPtr _handle;
    private readonly Thread _poller;
    private volatile bool _stopping;

    /// <summary>增量事件（后台线程）。内核产生顺序即触发顺序。</summary>
    public event Action<IReadOnlyList<CoreEvent>>? Events;

    /// <summary>事件订阅方抛出异常时触发（在后台线程）。轮询线程不会因订阅方异常而终止。</summary>
    public event Action<Exception>? SubscriberFaulted;

    public CoreSession(CoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _handle = NativeMethods.Create(options.ToJson(), out string? error);
        if (_handle == IntPtr.Zero)
        {
            throw new CoreException("create_failed", error ?? "内核创建失败");
        }

        uint abi = NativeMethods.AbiVersion();
        if (abi != Protocol.AbiVersion)
        {
            NativeMethods.Destroy(_handle);
            throw new CoreException("abi_mismatch", $"内核 ABI 版本 {abi} 与绑定层 {Protocol.AbiVersion} 不一致");
        }

        _poller = new Thread(PollLoop) { IsBackground = true, Name = "FileSelector.Core events" };
        _poller.Start();
    }

    public AddPathsResult AddPaths(IEnumerable<string> paths, SourceKind kind) =>
        Protocol.ParseAddPaths(Call(Protocol.AddPaths(paths, kind)));

    public int Remove(IEnumerable<ulong> ids) => Call(Protocol.Remove(ids)).GetProperty("removed").GetInt32();

    public int Exclude(ulong source, IEnumerable<ulong> ids) => Call(Protocol.Exclude(source, ids)).GetProperty("excluded").GetInt32();

    public int Include(ulong source, IEnumerable<ulong> ids) => Call(Protocol.Include(source, ids)).GetProperty("included").GetInt32();

    public int Rescan(IEnumerable<ulong> ids) => Call(Protocol.Rescan(ids)).GetProperty("scheduled").GetInt32();

    public void SetSort(SortKey key, bool descending) => Call(Protocol.SetSort(key, descending));

    public void SetExtensions(IEnumerable<string> extensions) => Call(Protocol.SetExtensions(extensions));

    /// <summary>设置并发；返回内核实际采用的值（1–32）。</summary>
    public int SetMaxScanThreads(int value) => Call(Protocol.SetMaxScanThreads(value)).GetProperty("value").GetInt32();

    public SelectorResult GetResult() => Protocol.ParseResult(Call(Protocol.GetResult));

    public SelectorSnapshot Snapshot() => Protocol.ParseSnapshot(Call(Protocol.Snapshot));

    private System.Text.Json.JsonElement Call(string request) => Protocol.Unwrap(NativeMethods.Call(_handle, request));

    private void PollLoop()
    {
        while (!_stopping)
        {
            IReadOnlyList<CoreEvent> events = Protocol.ParseEvents(NativeMethods.Poll(_handle, PollTimeoutMs));
            if (events.Count > 0)
            {
                try
                {
                    Events?.Invoke(events);
                }
                catch (Exception exception)
                {
                    // 订阅方异常不能中断轮询线程（否则界面从此不再更新）；交给宿主记录。
                    SubscriberFaulted?.Invoke(exception);
                }
            }
        }
    }

    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        NativeMethods.Wake(_handle);
        if (!_poller.Join(TimeSpan.FromSeconds(10)))
        {
            // 轮询线程未能退出：宁可不销毁句柄，也不能在它仍可能使用句柄时释放。
            return;
        }

        Events = null;
        NativeMethods.Destroy(_handle);
    }
}
