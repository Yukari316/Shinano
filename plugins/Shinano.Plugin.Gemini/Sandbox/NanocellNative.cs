using System.Buffers;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Shinano.Plugin.Gemini.Sandbox;

/// <summary>
/// <c>nanocell-ffi</c> C-ABI 原生动态库绑定封装：全程采用零 <c>unsafe</c> 的标准 <see cref="DllImportAttribute" />
/// 与 <see cref="NativeLibrary.SetDllImportResolver" />，结合 <see cref="MemoryMarshal.GetReference{T}(ReadOnlySpan{T})" />
/// 实现入参零拷贝、结合 <see cref="ArrayPool{T}" /> 实现字符串与 JSON 池化编解码，并以静态常驻托管委托
/// 稳定承接 Rust 侧 PTC 与受控外部工具回调。
/// </summary>
public sealed class NanocellNative : IDisposable
{
    /// <summary>期望的 <c>nanocell-ffi</c> ABI 版本号。</summary>
    public const uint EXPECTED_ABI_VERSION = 1;

    private const string LIBRARY_NAME               = "nanocell_ffi";
    private const int    INITIAL_JSON_BUFFER_LENGTH = 1024;

    private static readonly Lock LoadLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // 静态常驻委托与预封送函数指针：避免重复分配 thunk，同时确保永不被 GC 回收。
    private static readonly PtcCallbackExDelegate    PtcCallbackHandler    = OnPtcCallbackEx;
    private static readonly StagedCallbackExDelegate StagedCallbackHandler = OnStagedCallbackEx;
    private static readonly nint                     PtcCallbackPointer    = Marshal.GetFunctionPointerForDelegate(PtcCallbackHandler);
    private static readonly nint                     StagedCallbackPointer = Marshal.GetFunctionPointerForDelegate(StagedCallbackHandler);

    // 进程级回调分发表：以溢出安全的递增 ID（跳过 0 且 TryAdd 防冲突）替代裸 GCHandle，
    // 防止 Rust 脱离执行的后台任务在会话销毁后访问已释放句柄或串话到新会话。
    private static readonly ConcurrentDictionary<nint, NanocellCallbackDispatcher> Dispatchers = new();
    private static ulong NextDispatcherId;

    private static string?         PreferredLibraryPath;
    private static nint            LoadedHandle;
    private static NanocellNative? Instance;

    static NanocellNative() =>
        NativeLibrary.SetDllImportResolver(typeof(NanocellNative).Assembly, ResolveLibrary);

    private NanocellNative(NanocellCapabilities capabilities) => Capabilities = capabilities;

    /// <summary>已加载 <c>nanocell_ffi</c> 原生库上报的能力与构建元数据。</summary>
    public NanocellCapabilities Capabilities { get; }

    /// <summary>返回当前平台对应的 <c>nanocell_ffi</c> 动态库文件名。</summary>
    public static string PlatformLibraryFileName =>
        OperatingSystem.IsWindows()
            ? "nanocell_ffi.dll"
            : OperatingSystem.IsMacOS()
                ? "libnanocell_ffi.dylib"
                : "libnanocell_ffi.so";

    /// <summary>返回当前平台运行时标识符（如 <c>win-x64</c>、<c>linux-x64</c>、<c>linux-arm64</c>）。</summary>
    public static string CurrentRid
    {
        get
        {
            string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
            string arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64   => "x64",
                Architecture.Arm64 => "arm64",
                Architecture.X86   => "x86",
                _                  => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()
            };
            return $"{os}-{arch}";
        }
    }

    /// <summary>加载（并进程级复用）<c>nanocell_ffi</c> 原生库，校验 ABI 版本；不指定路径时自动按宿主目录与相对工程目录解析。</summary>
    public static NanocellNative Load(string? libraryPath = null)
    {
        lock (LoadLock)
        {
            if (Instance is not null)
                return Instance;

            if (!string.IsNullOrWhiteSpace(libraryPath))
            {
                string fullPath = Path.GetFullPath(libraryPath);
                if (!File.Exists(fullPath))
                    throw new FileNotFoundException($"找不到 nanocell_ffi 动态库：{fullPath}", fullPath);
                PreferredLibraryPath = fullPath;
            }

            try
            {
                uint abi = NativeMethods.AbiVersion();
                if (abi != EXPECTED_ABI_VERSION)
                    throw new InvalidOperationException($"nanocell_ffi ABI 版本不匹配：期望 {EXPECTED_ABI_VERSION}，实际 {abi}");

                NanocellCapabilities capabilities = ConsumeBufferJson<NanocellCapabilities>(NativeMethods.CapabilitiesJson())
                                                    ?? new NanocellCapabilities { AbiVersion = abi };
                Instance = new NanocellNative(capabilities);
                return Instance;
            }
            catch
            {
                if (LoadedHandle == 0)
                    PreferredLibraryPath = null;
                throw;
            }
        }
    }

    /// <summary>按优先级自动探测 <c>nanocell_ffi</c> 动态库路径；找不到时返回 null。</summary>
    public static string? DiscoverLibraryPath(string? configuredPath, string? dataDirectory = null)
    {
        string fileName = PlatformLibraryFileName;
        string rid = CurrentRid;

        foreach (string candidate in EnumerateLibraryCandidates(configuredPath, dataDirectory, fileName, rid))
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>按优先级自动探测 L2 Bash <c>wasm/</c> 资产目录（须包含 <c>brush.wasm</c>）；找不到时返回 null。</summary>
    public static string? DiscoverWasmDir(string? configuredPath, string? dataDirectory = null)
    {
        foreach (string candidate in EnumerateWasmDirCandidates(configuredPath, dataDirectory))
        {
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "brush.wasm")))
                return Path.GetFullPath(candidate);
        }

        return null;
    }

    /// <summary>创建进程级 Rust 运行时句柄。</summary>
    public nint CreateRuntime(NanocellRuntimeConfig config)
    {
        using PooledBufferWriter json = SerializeJsonPooled(config);
        ReadOnlySpan<byte> span = json.WrittenSpan;
        nint handle = NativeMethods.RuntimeCreate(in MemoryMarshal.GetReference(span), (nuint)span.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (handle == 0)
            throw new InvalidOperationException(error ?? "创建 nanocell 运行时失败");
        return handle;
    }

    /// <summary>销毁 Rust 运行时句柄。</summary>
    public void DestroyRuntime(nint runtime)
    {
        if (runtime == 0) return;
        NativeMethods.RuntimeDestroy(runtime);
    }

    /// <summary>创建与运行时绑定的取消句柄。</summary>
    public nint CreateAbortHandle(nint runtime) => NativeMethods.AbortCreate(runtime);

    /// <summary>触发取消信号，立即中断正在执行的 L1 或 L2 沙箱任务。</summary>
    public void TriggerAbort(nint abortHandle)
    {
        if (abortHandle == 0) return;
        NativeMethods.AbortTrigger(abortHandle);
    }

    /// <summary>销毁取消句柄。</summary>
    public void DestroyAbortHandle(nint abortHandle)
    {
        if (abortHandle == 0) return;
        NativeMethods.AbortDestroy(abortHandle);
    }

    /// <summary>创建独立沙箱会话。</summary>
    public nint CreateSession(nint runtime, NanocellSessionConfig config)
    {
        using PooledBufferWriter json = SerializeJsonPooled(config);
        ReadOnlySpan<byte> span = json.WrittenSpan;
        nint handle = NativeMethods.SessionCreate(runtime, in MemoryMarshal.GetReference(span), (nuint)span.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (handle == 0)
            throw new InvalidOperationException(error ?? "创建 nanocell 会话失败");
        return handle;
    }

    /// <summary>查询原生协作式取消令牌是否已被触发（仅限在途 <c>*_ex</c> 回调期间调用）。</summary>
    internal bool IsCancelRequested(nint cancelToken) =>
        cancelToken != 0 && NativeMethods.CancelIsRequested(cancelToken) != 0;

    /// <summary>销毁沙箱会话（Rust 侧会先中止全部在途执行并等待回调排空）。</summary>
    public void DestroySession(nint session)
    {
        if (session == 0) return;
        NativeMethods.SessionDestroy(session);
    }

    /// <summary>向指定会话的全部在途执行与宿主回调发送中止信号。</summary>
    public void AbortAll(nint session)
    {
        if (session == 0) return;
        NativeMethods.SessionAbortAll(session);
    }

    /// <summary>热更新会话网络访问策略。</summary>
    public void SetNetworkPolicy(nint session, NanocellNetworkPolicy policy)
    {
        using PooledBufferWriter json = SerializeJsonPooled(policy);
        ReadOnlySpan<byte> span = json.WrittenSpan;
        int status = NativeMethods.SessionSetNetworkPolicy(session, in MemoryMarshal.GetReference(span), (nuint)span.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (status != 0)
            throw new InvalidOperationException(error ?? "更新沙箱网络策略失败");
    }

    /// <summary>原子替换会话的整张 PTC 工具规格表（传入空集合即清空，避免已停用工具残留在存根中）。</summary>
    public void ReplacePtcTools(nint session, IReadOnlyList<NanocellPtcToolSpec> specs)
    {
        using PooledBufferWriter json = SerializeJsonPooled(specs);
        ReadOnlySpan<byte> span = json.WrittenSpan;
        int status = NativeMethods.SessionReplacePtcTools(session, in MemoryMarshal.GetReference(span), (nuint)span.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (status != 0)
            throw new InvalidOperationException(error ?? "替换 PTC 工具表失败");
    }

    /// <summary>原子替换会话的整张受控外部工具规格表。</summary>
    public void ReplaceStagedTools(nint session, IReadOnlyList<NanocellStagedToolSpec> specs)
    {
        using PooledBufferWriter json = SerializeJsonPooled(specs);
        ReadOnlySpan<byte> span = json.WrittenSpan;
        int status = NativeMethods.SessionReplaceStagedTools(session, in MemoryMarshal.GetReference(span), (nuint)span.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (status != 0)
            throw new InvalidOperationException(error ?? "替换受控外部工具表失败");
    }

    /// <summary>登记回调分发器并返回非零唯一句柄 ID（自动跳过 0 并在理论回绕时通过 TryAdd 规避碰撞）。</summary>
    internal static nint RegisterDispatcher(NanocellCallbackDispatcher dispatcher)
    {
        while (true)
        {
            ulong raw = Interlocked.Increment(ref NextDispatcherId);
            nint id = unchecked((nint)raw);
            if (id == 0)
                continue;
            if (Dispatchers.TryAdd(id, dispatcher))
                return id;
        }
    }

    /// <summary>注销回调分发器，确保销毁后的会话不再接收任何迟到回调。</summary>
    internal static void UnregisterDispatcher(nint dispatcherId)
    {
        if (dispatcherId != 0)
            Dispatchers.TryRemove(dispatcherId, out _);
    }

    /// <summary>安装会话带取消令牌传播的 PTC 与受控外部工具 C 回调桥接。</summary>
    internal void BindCallbacks(nint session, nint callbackContextId)
    {
        if (NativeMethods.SessionSetPtcHandlerEx(session, PtcCallbackPointer, callbackContextId) != 0)
            throw new InvalidOperationException("绑定沙箱 PTC 回调失败");
        if (NativeMethods.SessionSetStagedHandlerEx(session, StagedCallbackPointer, callbackContextId) != 0)
            throw new InvalidOperationException("绑定沙箱受控外部工具回调失败");
    }

    /// <summary>清除会话回调指针（销毁前调用，防止在途回调访问已释放上下文）。</summary>
    internal void ClearCallbacks(nint session)
    {
        if (session == 0) return;
        NativeMethods.SessionSetPtcHandlerEx(session, 0, 0);
        NativeMethods.SessionSetStagedHandlerEx(session, 0, 0);
    }

    /// <summary>生成指定语言（<c>ts</c> 或 <c>py</c>）的 PTC + 受控外部工具声明存根。</summary>
    public string GenerateStubs(nint session, string lang)
    {
        using PooledUtf8Text langBuf = EncodeUtf8Pooled(lang);
        ReadOnlySpan<byte> span = langBuf.Span;
        NanocellBuffer outBuf = span.IsEmpty
            ? NativeMethods.SessionGenerateStubsEmpty(session, 0, 0, out NanocellBuffer err)
            : NativeMethods.SessionGenerateStubs(session, in MemoryMarshal.GetReference(span), (nuint)span.Length, out err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferUtf8(outBuf);
    }

    /// <summary>在会话中同步执行一段代码或 Bash 命令（须在后台线程池线程中调用以免阻塞异步调度）。</summary>
    public NanocellExecResult Exec(nint runtime, nint session, NanocellExecRequest request, byte[]? stdin, nint abortHandle)
    {
        using PooledBufferWriter reqJson = SerializeJsonPooled(request);
        ReadOnlySpan<byte> reqSpan = reqJson.WrittenSpan;
        NanocellBuffer outBuf;
        NanocellBuffer err;
        if (stdin is { Length: > 0 })
        {
            ReadOnlySpan<byte> stdinSpan = stdin;
            outBuf = NativeMethods.SessionExec(
                runtime,
                session,
                in MemoryMarshal.GetReference(reqSpan),
                (nuint)reqSpan.Length,
                in MemoryMarshal.GetReference(stdinSpan),
                (nuint)stdinSpan.Length,
                abortHandle,
                out err);
        }
        else
        {
            outBuf = NativeMethods.SessionExecNoStdin(
                runtime,
                session,
                in MemoryMarshal.GetReference(reqSpan),
                (nuint)reqSpan.Length,
                0,
                0,
                abortHandle,
                out err);
        }

        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferJson<NanocellExecResult>(outBuf)
               ?? throw new InvalidOperationException("反序列化沙箱执行结果失败");
    }

    /// <summary>向会话 VFS 写入文件（入参零拷贝直传原生层）。</summary>
    public void VfsWrite(nint session, string path, ReadOnlySpan<byte> data, bool recursive = true)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));

        byte recursiveFlag = recursive ? (byte)1 : (byte)0;
        int status;
        NanocellBuffer err;
        if (data.IsEmpty)
        {
            status = NativeMethods.SessionVfsWriteEmpty(
                session,
                in MemoryMarshal.GetReference(pathSpan),
                (nuint)pathSpan.Length,
                0,
                0,
                recursiveFlag,
                out err);
        }
        else
        {
            status = NativeMethods.SessionVfsWrite(
                session,
                in MemoryMarshal.GetReference(pathSpan),
                (nuint)pathSpan.Length,
                in MemoryMarshal.GetReference(data),
                (nuint)data.Length,
                recursiveFlag,
                out err);
        }

        string? error = ConsumeBufferUtf8OrNull(err);
        if (status != 0)
            throw new InvalidOperationException(error ?? $"写入沙箱 VFS 文件失败：{path}");
    }

    /// <summary>从会话 VFS 读取原始字节。</summary>
    public byte[] VfsRead(nint session, string path)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));

        NanocellBuffer outBuf = NativeMethods.SessionVfsRead(session, in MemoryMarshal.GetReference(pathSpan), (nuint)pathSpan.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferBytes(outBuf);
    }

    /// <summary>从会话 VFS 指定偏移读取至多 <paramref name="maxLen" /> 字节，避免大文件预览触发整文件拷贝。</summary>
    public byte[] VfsReadRange(nint session, string path, ulong offset, int maxLen)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));
        ArgumentOutOfRangeException.ThrowIfNegative(maxLen);
        if (maxLen == 0)
            return [];

        NanocellBuffer outBuf = NativeMethods.SessionVfsReadRange(
            session,
            in MemoryMarshal.GetReference(pathSpan),
            (nuint)pathSpan.Length,
            offset,
            (nuint)maxLen,
            out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferBytes(outBuf);
    }

    /// <summary>读取会话 VFS 路径元数据。</summary>
    public NanocellVfsStat VfsStat(nint session, string path)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));

        NanocellBuffer outBuf = NativeMethods.SessionVfsStat(session, in MemoryMarshal.GetReference(pathSpan), (nuint)pathSpan.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferJson<NanocellVfsStat>(outBuf)
               ?? throw new InvalidOperationException($"解析 VFS 元数据失败：{path}");
    }

    /// <summary>列出会话 VFS 目录内容。</summary>
    public NanocellVfsDirEntry[] VfsListDir(nint session, string path)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));

        NanocellBuffer outBuf = NativeMethods.SessionVfsListDir(session, in MemoryMarshal.GetReference(pathSpan), (nuint)pathSpan.Length, out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (error is not null)
        {
            FreeBuffer(outBuf);
            throw new InvalidOperationException(error);
        }

        return ConsumeBufferJson<NanocellVfsDirEntry[]>(outBuf) ?? [];
    }

    /// <summary>删除会话 VFS 路径。</summary>
    public void VfsRemove(nint session, string path, bool recursive = false, bool force = false)
    {
        using PooledUtf8Text pathBuf = EncodeUtf8Pooled(path);
        ReadOnlySpan<byte> pathSpan = pathBuf.Span;
        if (pathSpan.IsEmpty)
            throw new ArgumentException("沙箱 VFS 路径不能为空", nameof(path));

        int status = NativeMethods.SessionVfsRm(
            session,
            in MemoryMarshal.GetReference(pathSpan),
            (nuint)pathSpan.Length,
            recursive ? (byte)1 : (byte)0,
            force ? (byte)1 : (byte)0,
            out NanocellBuffer err);
        string? error = ConsumeBufferUtf8OrNull(err);
        if (status != 0)
            throw new InvalidOperationException(error ?? $"删除沙箱路径失败：{path}");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Rust cdylib 进程级复用并随进程退出自动卸载，不主动 FreeLibrary 以避免跨线程 TLS 竞态。
    }

    internal void WriteReplyToSink(nint replySink, NanocellHostToolReply reply)
    {
        if (replySink == 0) return;

        if (reply.Error is not null)
        {
            string message = reply.Error.Length > 0 ? reply.Error : "工具执行失败";
            WriteErrorToSink(replySink, message);
            return;
        }

        if (reply.BinaryData is not null)
        {
            string mime = string.IsNullOrWhiteSpace(reply.BinaryMediaType)
                ? "application/octet-stream"
                : reply.BinaryMediaType;
            using PooledUtf8Text mimeBuf = EncodeUtf8Pooled(mime);
            ReadOnlySpan<byte> mimeSpan = mimeBuf.Span;
            if (reply.BinaryData.Length > 0)
            {
                ReadOnlySpan<byte> dataSpan = reply.BinaryData;
                NativeMethods.ReplySetBinary(
                    replySink,
                    in MemoryMarshal.GetReference(mimeSpan),
                    (nuint)mimeSpan.Length,
                    in MemoryMarshal.GetReference(dataSpan),
                    (nuint)dataSpan.Length);
            }
            else
            {
                NativeMethods.ReplySetBinaryEmpty(
                    replySink,
                    in MemoryMarshal.GetReference(mimeSpan),
                    (nuint)mimeSpan.Length,
                    0,
                    0);
            }

            return;
        }

        if (reply.Json is not null)
        {
            using PooledUtf8Text jsonBuf = EncodeUtf8Pooled(reply.Json);
            ReadOnlySpan<byte> span = jsonBuf.Span;
            if (span.IsEmpty)
                NativeMethods.ReplySetJsonEmpty(replySink, 0, 0);
            else
                NativeMethods.ReplySetJson(replySink, in MemoryMarshal.GetReference(span), (nuint)span.Length);
            return;
        }

        string text = reply.Text ?? string.Empty;
        using PooledUtf8Text textBuf = EncodeUtf8Pooled(text);
        ReadOnlySpan<byte> textSpan = textBuf.Span;
        if (textSpan.IsEmpty)
            NativeMethods.ReplySetTextEmpty(replySink, 0, 0);
        else
            NativeMethods.ReplySetText(replySink, in MemoryMarshal.GetReference(textSpan), (nuint)textSpan.Length);
    }

    private static void WriteErrorToSink(nint replySink, string errorMessage)
    {
        if (replySink == 0) return;

        try
        {
            string effective = string.IsNullOrEmpty(errorMessage) ? "工具执行失败" : errorMessage;
            using PooledUtf8Text errBuf = EncodeUtf8Pooled(effective);
            ReadOnlySpan<byte> span = errBuf.Span;
            NativeMethods.ReplySetError(replySink, in MemoryMarshal.GetReference(span), (nuint)span.Length);
        }
        catch
        {
            // 严禁托管异常穿透非托管 C 回调边界导致 CLR 直接终止进程。
        }
    }

    private static void OnPtcCallbackEx(
        nint  userData,
        nint  metaJsonPtr,
        nuint metaJsonLen,
        nint  binaryPtr,
        nuint binaryLen,
        nint  cancelToken,
        nint  replySink)
    {
        if (userData == 0)
        {
            WriteErrorToSink(replySink, "沙箱回调未绑定上下文");
            return;
        }

        try
        {
            if (cancelToken != 0 && NativeMethods.CancelIsRequested(cancelToken) != 0)
            {
                WriteErrorToSink(replySink, "沙箱 PTC 调用已取消");
                return;
            }

            if (!Dispatchers.TryGetValue(userData, out NanocellCallbackDispatcher? dispatcher))
            {
                WriteErrorToSink(replySink, "沙箱会话已关闭，取消执行迟到的工具调用");
                return;
            }

            string metaJson = ReadNativeUtf8(metaJsonPtr, metaJsonLen, defaultValue: "{}");
            // 当前 PTC 工具均消费 JSON 参数并在 Rust 侧配置了 maxBinaryInputBytes=0，不复制未使用的二进制入参。
            NanocellHostToolReply reply = dispatcher.HandlePtc(metaJson, null, cancelToken);
            dispatcher.Native.WriteReplyToSink(replySink, reply);
        }
        catch (Exception exception)
        {
            WriteErrorToSink(replySink, $"宿主 PTC 回调异常：{exception.Message}");
        }
    }

    private static void OnStagedCallbackEx(
        nint  userData,
        nint  invocationJsonPtr,
        nuint invocationJsonLen,
        nint  cancelToken,
        nint  replySink)
    {
        if (userData == 0)
        {
            WriteErrorToSink(replySink, "沙箱受控工具回调未绑定上下文");
            return;
        }

        try
        {
            if (cancelToken != 0 && NativeMethods.CancelIsRequested(cancelToken) != 0)
            {
                WriteErrorToSink(replySink, "受控外部工具调用已取消");
                return;
            }

            if (!Dispatchers.TryGetValue(userData, out NanocellCallbackDispatcher? dispatcher))
            {
                WriteErrorToSink(replySink, "沙箱会话已关闭，取消执行迟到的受控外部工具");
                return;
            }

            string invJson = ReadNativeUtf8(invocationJsonPtr, invocationJsonLen, defaultValue: "{}");
            NanocellHostToolReply reply = dispatcher.HandleStaged(invJson, cancelToken);
            dispatcher.Native.WriteReplyToSink(replySink, reply);
        }
        catch (Exception exception)
        {
            WriteErrorToSink(replySink, $"宿主受控外部工具异常：{exception.Message}");
        }
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LIBRARY_NAME, StringComparison.Ordinal))
            return 0;

        lock (LoadLock)
        {
            if (LoadedHandle != 0)
                return LoadedHandle;

            if (!string.IsNullOrEmpty(PreferredLibraryPath) && File.Exists(PreferredLibraryPath))
            {
                LoadedHandle = NativeLibrary.Load(PreferredLibraryPath);
                return LoadedHandle;
            }

            // 优先走默认加载器：直接命中发布包中放在 host/（AppContext.BaseDirectory）的对应平台原生库。
            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out nint defaultHandle))
            {
                LoadedHandle = defaultHandle;
                return LoadedHandle;
            }

            string? discovered = DiscoverLibraryPath(configuredPath: null, dataDirectory: null);
            if (discovered is not null)
            {
                LoadedHandle = NativeLibrary.Load(discovered);
                return LoadedHandle;
            }

            return 0;
        }
    }

    private static string ReadNativeUtf8(nint ptr, nuint length, string defaultValue)
    {
        if (ptr == 0 || length == 0)
            return defaultValue;

        int len = checked((int)length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            Marshal.Copy(ptr, rented, 0, len);
            return Encoding.UTF8.GetString(rented, 0, len);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static byte[] ConsumeBufferBytes(NanocellBuffer buf)
    {
        try
        {
            if (buf.Ptr == 0 || buf.Len == 0)
                return [];

            int len = checked((int)buf.Len);
            byte[] copy = new byte[len];
            Marshal.Copy(buf.Ptr, copy, 0, len);
            return copy;
        }
        finally
        {
            FreeBuffer(buf);
        }
    }

    private static string ConsumeBufferUtf8(NanocellBuffer buf)
    {
        try
        {
            return ReadNativeUtf8(buf.Ptr, buf.Len, defaultValue: string.Empty);
        }
        finally
        {
            FreeBuffer(buf);
        }
    }

    private static string? ConsumeBufferUtf8OrNull(NanocellBuffer buf) =>
        buf.Ptr == 0 ? null : ConsumeBufferUtf8(buf);

    private static T? ConsumeBufferJson<T>(NanocellBuffer buf)
    {
        try
        {
            if (buf.Ptr == 0 || buf.Len == 0)
                return default;

            int len = checked((int)buf.Len);
            byte[] rented = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                Marshal.Copy(buf.Ptr, rented, 0, len);
                return JsonSerializer.Deserialize<T>(rented.AsSpan(0, len), JsonOptions);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
        finally
        {
            FreeBuffer(buf);
        }
    }

    private static void FreeBuffer(NanocellBuffer buf)
    {
        if (buf.Ptr != 0)
            NativeMethods.BufferFree(buf);
    }

    private static PooledBufferWriter SerializeJsonPooled<T>(T value)
    {
        PooledBufferWriter writer = new(INITIAL_JSON_BUFFER_LENGTH);
        try
        {
            using Utf8JsonWriter jsonWriter = new(writer);
            JsonSerializer.Serialize(jsonWriter, value, JsonOptions);
            jsonWriter.Flush();
            return writer;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static PooledUtf8Text EncodeUtf8Pooled(string value)
    {
        if (string.IsNullOrEmpty(value))
            return default;

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(value, rented);
            return new PooledUtf8Text(rented, written);
        }
        catch
        {
            ArrayPool<byte>.Shared.Return(rented);
            throw;
        }
    }

    private static IEnumerable<string> EnumerateLibraryCandidates(string? configuredPath, string? dataDirectory, string fileName, string rid)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string trimmed = configuredPath.Trim();
            yield return trimmed;
            yield return Path.Combine(trimmed, fileName);
            yield return Path.Combine(trimmed, rid, fileName);
        }

        string? envPath = Environment.GetEnvironmentVariable("SHINANO_NANOCELL_FFI");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            yield return envPath.Trim();
            yield return Path.Combine(envPath.Trim(), fileName);
        }

        // 发布包默认将对应目标平台的单份原生库直接放在 host/（AppContext.BaseDirectory）目录。
        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, fileName);

        string? pluginDir = Path.GetDirectoryName(typeof(NanocellNative).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            yield return Path.Combine(pluginDir, fileName);
            yield return Path.Combine(pluginDir, "assets", "native", rid, fileName);
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
        {
            yield return Path.Combine(dataDirectory, "nanocell", rid, fileName);
            yield return Path.Combine(dataDirectory, "nanocell", fileName);
        }

        // 本地开发：按统一 DEV 目录结构使用相对同级工程 ../nanocell/target/{release,debug}/<fileName>。
        foreach (string root in GetAncestorDirectories(pluginDir, baseDir))
        {
            yield return Path.Combine(root, "nanocell", "target", "release", fileName);
            yield return Path.Combine(root, "nanocell", "target", "debug", fileName);
        }
    }

    private static IEnumerable<string> EnumerateWasmDirCandidates(string? configuredPath, string? dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
            yield return configuredPath.Trim();

        string? envDir = Environment.GetEnvironmentVariable("SHINANO_NANOCELL_WASM_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
            yield return envDir.Trim();

        string baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "nanocell-wasm");

        string? pluginDir = Path.GetDirectoryName(typeof(NanocellNative).Assembly.Location);
        if (!string.IsNullOrWhiteSpace(pluginDir))
        {
            yield return Path.Combine(pluginDir, "assets", "nanocell-wasm");
            yield return Path.Combine(pluginDir, "wasm");
        }

        if (!string.IsNullOrWhiteSpace(dataDirectory))
            yield return Path.Combine(dataDirectory, "nanocell", "wasm");

        foreach (string root in GetAncestorDirectories(pluginDir, baseDir))
            yield return Path.Combine(root, "nanocell", "packages", "runtime-brush", "wasm");
    }

    private static IEnumerable<string> GetAncestorDirectories(string? startA, string? startB)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        string?[] starts = [startA, startB];
        foreach (string? start in starts)
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            DirectoryInfo? dir = new(start);
            for (int depth = 0; dir is not null && depth < 7; depth++, dir = dir.Parent)
            {
                if (seen.Add(dir.FullName))
                    yield return dir.FullName;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NanocellBuffer
    {
        public nint  Ptr;
        public nuint Len;
        public nuint Cap;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PtcCallbackExDelegate(
        nint  userData,
        nint  metaJsonPtr,
        nuint metaJsonLen,
        nint  binaryPtr,
        nuint binaryLen,
        nint  cancelToken,
        nint  replySink);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StagedCallbackExDelegate(
        nint  userData,
        nint  invocationJsonPtr,
        nuint invocationJsonLen,
        nint  cancelToken,
        nint  replySink);

    private readonly struct PooledUtf8Text : IDisposable
    {
        private readonly byte[]? _buffer;
        private readonly int     _length;

        public PooledUtf8Text(byte[] buffer, int length)
        {
            _buffer = buffer;
            _length = length;
        }

        public ReadOnlySpan<byte> Span => _buffer is null || _length == 0 ? ReadOnlySpan<byte>.Empty : _buffer.AsSpan(0, _length);

        public void Dispose()
        {
            if (_buffer is not null)
                ArrayPool<byte>.Shared.Return(_buffer);
        }
    }

    private sealed class PooledBufferWriter : IBufferWriter<byte>, IDisposable
    {
        private byte[]? _buffer;
        private int     _written;

        public PooledBufferWriter(int initialCapacity) =>
            _buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);

        public ReadOnlySpan<byte> WrittenSpan =>
            _buffer is null ? ReadOnlySpan<byte>.Empty : _buffer.AsSpan(0, _written);

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            // SAFE: EnsureCapacity 已保证 _buffer 非空。
            return _buffer!.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            EnsureCapacity(sizeHint);
            // SAFE: EnsureCapacity 已保证 _buffer 非空。
            return _buffer!.AsSpan(_written);
        }

        public void Dispose()
        {
            byte[]? buf = _buffer;
            _buffer  = null;
            _written = 0;
            if (buf is not null)
                ArrayPool<byte>.Shared.Return(buf);
        }

        private void EnsureCapacity(int sizeHint)
        {
            int needed = Math.Max(sizeHint, 1);
            // SAFE: 释放前 _buffer 始终有效。
            byte[] current = _buffer ?? throw new ObjectDisposedException(nameof(PooledBufferWriter));
            if (current.Length - _written >= needed)
                return;

            int newSize = Math.Max(current.Length * 2, _written + needed);
            byte[] next = ArrayPool<byte>.Shared.Rent(newSize);
            current.AsSpan(0, _written).CopyTo(next);
            ArrayPool<byte>.Shared.Return(current);
            _buffer = next;
        }
    }

    // 使用传统 DllImport 配合 ExactSpelling 与 blittable 参数（in byte / nint / byte）保证零 unsafe 与入参零拷贝。
    private static class NativeMethods
    {
        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_ffi_abi_version", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern uint AbiVersion();

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_ffi_capabilities_json", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer CapabilitiesJson();

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_buffer_free", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void BufferFree(NanocellBuffer buf);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_json", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetJson(nint replySink, in byte jsonPtr, nuint jsonLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_json", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetJsonEmpty(nint replySink, nint jsonPtr, nuint jsonLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_text", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetText(nint replySink, in byte textPtr, nuint textLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_text", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetTextEmpty(nint replySink, nint textPtr, nuint textLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_binary", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetBinary(nint replySink, in byte mediaTypePtr, nuint mediaTypeLen, in byte dataPtr, nuint dataLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_binary", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetBinaryEmpty(nint replySink, in byte mediaTypePtr, nuint mediaTypeLen, nint dataPtr, nuint dataLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_reply_set_error", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void ReplySetError(nint replySink, in byte errPtr, nuint errLen);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_runtime_create", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern nint RuntimeCreate(in byte configJsonPtr, nuint configJsonLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_runtime_destroy", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void RuntimeDestroy(nint runtime);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_abort_create", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern nint AbortCreate(nint runtime);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_abort_trigger", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void AbortTrigger(nint abort);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_abort_destroy", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void AbortDestroy(nint abort);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_cancel_is_requested", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern byte CancelIsRequested(nint token);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_create", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern nint SessionCreate(nint runtime, in byte configJsonPtr, nuint configJsonLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_destroy", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void SessionDestroy(nint session);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_abort_all", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionAbortAll(nint session);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_set_network_policy", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionSetNetworkPolicy(nint session, in byte policyJsonPtr, nuint policyJsonLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_replace_ptc_tools", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionReplacePtcTools(nint session, in byte specsJsonPtr, nuint specsJsonLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_set_ptc_handler_ex", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionSetPtcHandlerEx(nint session, nint callback, nint userData);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_replace_staged_tools", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionReplaceStagedTools(nint session, in byte specsJsonPtr, nuint specsJsonLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_set_staged_handler_ex", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionSetStagedHandlerEx(nint session, nint callback, nint userData);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_generate_stubs", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionGenerateStubs(nint session, in byte langPtr, nuint langLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_generate_stubs", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionGenerateStubsEmpty(nint session, nint langPtr, nuint langLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_exec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionExec(
            nint               runtime,
            nint               session,
            in byte            reqJsonPtr,
            nuint              reqJsonLen,
            in byte            stdinPtr,
            nuint              stdinLen,
            nint               abortHandle,
            out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_exec", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionExecNoStdin(
            nint               runtime,
            nint               session,
            in byte            reqJsonPtr,
            nuint              reqJsonLen,
            nint               stdinPtr,
            nuint              stdinLen,
            nint               abortHandle,
            out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_write", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionVfsWrite(
            nint               session,
            in byte            pathPtr,
            nuint              pathLen,
            in byte            dataPtr,
            nuint              dataLen,
            byte               recursive,
            out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_write", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionVfsWriteEmpty(
            nint               session,
            in byte            pathPtr,
            nuint              pathLen,
            nint               dataPtr,
            nuint              dataLen,
            byte               recursive,
            out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_read", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionVfsRead(nint session, in byte pathPtr, nuint pathLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_read_range", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionVfsReadRange(
            nint               session,
            in byte            pathPtr,
            nuint              pathLen,
            ulong              offset,
            nuint              maxLen,
            out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_stat", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionVfsStat(nint session, in byte pathPtr, nuint pathLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_list_dir", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern NanocellBuffer SessionVfsListDir(nint session, in byte pathPtr, nuint pathLen, out NanocellBuffer outError);

        [DllImport(LIBRARY_NAME, EntryPoint = "nanocell_session_vfs_rm", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int SessionVfsRm(nint session, in byte pathPtr, nuint pathLen, byte recursive, byte force, out NanocellBuffer outError);
    }
}

/// <summary>挂接在单个沙箱会话上的托管回调分发器，供 Rust 侧 PTC 与受控外部工具同步回调。</summary>
internal sealed class NanocellCallbackDispatcher
{
    public required NanocellNative Native { get; init; }
    public required Func<string, byte[]?, nint, NanocellHostToolReply> HandlePtc { get; init; }
    public required Func<string, nint, NanocellHostToolReply> HandleStaged { get; init; }
}
